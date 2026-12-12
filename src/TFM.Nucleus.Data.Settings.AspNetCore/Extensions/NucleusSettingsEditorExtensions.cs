using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TFM.Nucleus;
using TFM.Nucleus.Data.Settings;
using TFM.Nucleus.Data.Settings.AspNetCore;
using TFM.Nucleus.Data.Settings.AspNetCore.Editor;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the settings editor.</summary>
public static class NucleusSettingsEditorExtensions
{
    /// <summary>
    /// Adds the settings editor: the API and tag helpers for a Razor page, and what the Blazor
    /// components need. Nothing is reachable until
    /// <see cref="NucleusSettingsEditorOptions.AuthorizationPolicy"/> names a policy. The host maps
    /// the API with its own <c>MapControllers()</c>.
    /// </summary>
    public static NucleusSettingsBuilder AddEditor(this NucleusSettingsBuilder builder, Action<NucleusSettingsEditorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        IServiceCollection services = builder.Services;

        services.AddOptions<NucleusSettingsEditorOptions>().BindConfiguration(NucleusSettingsEditorOptions.SectionName);
        if (configure is not null)
            services.Configure(configure);

        // The editor's own options are never stored, or the editor could change who may use it.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<NucleusSettingsOptions>, ReserveEditorOptions>());

        services.AddAuthorization();
        services.TryAddScoped<SettingsEditorAccess>();

        // Who is signed in, for a user's own settings. A host with its own sign-in registers its own.
        services.AddHttpContextAccessor();
        services.TryAddScoped<IUserProvider, ClaimsUserProvider>();
        services.AddControllers().AddApplicationPart(typeof(SettingsEditorController).Assembly);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<MvcOptions>, SettingsEditorRouteConvention>());
        return builder;
    }

    private sealed class ReserveEditorOptions : IConfigureOptions<NucleusSettingsOptions>
    {
        public void Configure(NucleusSettingsOptions options)
        {
            if (!options.ReservedSections.Contains(NucleusSettingsEditorOptions.SectionName))
                options.ReservedSections.Add(NucleusSettingsEditorOptions.SectionName);
        }
    }
}
