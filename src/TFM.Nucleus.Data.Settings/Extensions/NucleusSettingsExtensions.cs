using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TFM.Nucleus.Data.Settings;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the stored settings.</summary>
public static class NucleusSettingsExtensions
{
    /// <summary>
    /// Adds the stored settings as the last, and so the winning, configuration source and registers
    /// what loads and edits them. Call it after <c>AddNucleusData()</c> and after every other
    /// configuration source is added. The values arrive when the host starts, or sooner through
    /// <see cref="LoadNucleusSettingsAsync"/>.
    /// </summary>
    public static NucleusSettingsBuilder AddNucleusSettings(this IHostApplicationBuilder builder, Action<NucleusSettingsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Services.AddNucleusSettings(builder.Configuration, configure);
    }

    /// <summary>The same registration for a host that is not built from an <see cref="IHostApplicationBuilder"/>.</summary>
    public static NucleusSettingsBuilder AddNucleusSettings(this IServiceCollection services, IConfigurationBuilder configuration,
        Action<NucleusSettingsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Idempotent: a second call adds no second source and no second set of services.
        NucleusSettingsConfigurationSource? source = configuration.Sources.OfType<NucleusSettingsConfigurationSource>().FirstOrDefault();
        if (source is null)
        {
            source = new NucleusSettingsConfigurationSource();
            configuration.Add(source);
        }

        services.AddOptions<NucleusSettingsOptions>().BindConfiguration(NucleusSettingsOptions.SectionName);
        if (configure is not null)
            services.Configure(configure);

        services.TryAddSingleton(source.Provider);
        services.TryAddSingleton(TimeProvider.System);
        // The default protector. A host's own, registered before this call, is kept.
        services.TryAddSingleton<ISettingProtector>(provider =>
            new SettingProtector(provider.GetRequiredService<IOptions<NucleusSettingsOptions>>().Value.EncryptionKey));
        services.TryAddSingleton<SettingsManager>();
        services.TryAddSingleton<ISettingsManager>(provider => provider.GetRequiredService<SettingsManager>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SettingsRefreshService>());
        return new NucleusSettingsBuilder(services);
    }

    /// <summary>
    /// Loads the stored settings now, instead of when the host starts. Call it after the provider
    /// is initialised and before anything reads an option that is stored, which is what a host that
    /// validates its options on start, or builds singletons before it runs, needs.
    /// </summary>
    /// <exception cref="SettingsException">The settings could not be loaded and <see cref="NucleusSettingsOptions.ContinueWhenUnavailable"/> is off.</exception>
    public static Task LoadNucleusSettingsAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<SettingsManager>().LoadAtStartupAsync(cancellationToken);
    }
}

/// <summary>Names the sections an editor shows.</summary>
public sealed class NucleusSettingsBuilder
{
    internal NucleusSettingsBuilder(IServiceCollection services) => Services = services;

    public IServiceCollection Services { get; }

    /// <summary>
    /// Registers an options class and the configuration section it is bound from, so an editor can
    /// show its settings with their types and defaults. It changes nothing about how the class is
    /// bound: every section reads the stored values whether it is registered here or not.
    /// </summary>
    public NucleusSettingsBuilder AddSection<T>(string name, Action<SettingsSectionBuilder<T>>? configure = null) where T : class, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim().Trim(':');

        bool registered = Services.Any(service => service.ImplementationInstance is SettingsSectionDescriptor existing
            && existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (registered)
            return this;

        SettingsSectionBuilder<T> section = new();
        configure?.Invoke(section);
        Services.AddSingleton<SettingsSectionDescriptor>(
            new SettingsSectionDescriptor<T>(name, section.TitleText ?? name, section.Restart, section.Secrets,
                section.AllUserEditable, section.UserPaths));
        return this;
    }
}
