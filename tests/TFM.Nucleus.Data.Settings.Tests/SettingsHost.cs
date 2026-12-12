using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TFM.Nucleus.Data.Settings.Tests.TestDoubles;

namespace TFM.Nucleus.Data.Settings.Tests;

public enum ShopMode
{
    Open,
    Closed,
}

/// <summary>The options class the tests register: one property of each kind an editor shows.</summary>
public sealed class ShopOptions
{
    [Range(1, 100)]
    public int MaxLines { get; set; } = 10;

    public bool Enabled { get; set; }

    [Display(Name = "Greeting text", Description = "Shown at the door.")]
    public string? Greeting { get; set; } = "hello";

    public string? ApiKey { get; set; }

    public ShopMode Mode { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public List<string> Origins { get; } = [];

    public FreightOptions Freight { get; } = new();

    public Dictionary<string, string> Labels { get; } = [];
}

public sealed class FreightOptions
{
    public decimal Rate { get; set; } = 9.5m;
}

/// <summary>A clock a test moves by hand, which also says when the refresh has started waiting on it.</summary>
internal sealed class RefreshClock : FakeTimeProvider
{
    private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task TimerCreated => _timerCreated.Task;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        _timerCreated.TrySetResult();
        return timer;
    }
}

internal sealed class NoForbiddenGreeting : IValidateOptions<ShopOptions>
{
    public ValidateOptionsResult Validate(string? name, ShopOptions options) =>
        options.Greeting == "forbidden" ? ValidateOptionsResult.Fail("The greeting is forbidden.") : ValidateOptionsResult.Success;
}

/// <summary>
/// One application as the package sees it: a configuration with another source in it, a container
/// with the settings registered, and an application name and a section of its own on the shared
/// test database.
/// </summary>
internal sealed class SettingsHost : IAsyncDisposable
{
    public static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    private readonly IObjectDataManager _database;
    private readonly ServiceProvider _services;

    public SettingsHost(IObjectDataManager database, Action<NucleusSettingsOptions>? configure = null, string? section = null,
        IDictionary<string, string?>? otherSource = null, string? application = null,
        Action<IServiceCollection>? hostServices = null)
    {
        _database = database;
        Application = application ?? $"test-{Guid.NewGuid():N}";
        Section = section ?? $"Shop{Guid.NewGuid():N}";
        (IObjectDataManager proxy, Counter) = CountingDataManager.Over(database);

        Configuration = new ConfigurationManager();
        Configuration.AddInMemoryCollection(otherSource ?? new Dictionary<string, string?>());

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(Configuration);
        services.AddSingleton(typeof(ILogger<>), typeof(ListLogger<>));
        services.AddSingleton(proxy);
        services.AddSingleton<TimeProvider>(Time);
        services.AddOptions<ShopOptions>().BindConfiguration(Section);
        services.AddSingleton<IValidateOptions<ShopOptions>, NoForbiddenGreeting>();
        hostServices?.Invoke(services);   // what the host registers of its own, ahead of the settings
        services.AddNucleusSettings(Configuration, options =>
            {
                options.ApplicationName = Application;
                options.EncryptionKey = Key;
                configure?.Invoke(options);
            })
            .AddSection<ShopOptions>(Section, shop => shop.Secret(o => o.ApiKey).Title("The shop")
                .UserEditable(o => o.Greeting).UserEditable(o => o.Origins).UserEditable(o => o.Labels));
        _services = services.BuildServiceProvider();
    }

    /// <summary>The application's name, which is its own scope on the shared test database.</summary>
    public string Application { get; }
    public string Section { get; }
    public ConfigurationManager Configuration { get; }
    public CountingDataManager Counter { get; }
    public RefreshClock Time { get; } = new();
    public IServiceProvider Services => _services;
    public ISettingsManager Manager => _services.GetRequiredService<ISettingsManager>();
    public ShopOptions Current => _services.GetRequiredService<IOptionsMonitor<ShopOptions>>().CurrentValue;

    public string Path(string name) => $"{Section}:{name}";

    public SettingField Field(string name, SettingScope scope = default) => Fields(scope).Single(field => field.Name == name);

    public IReadOnlyList<SettingField> Fields(SettingScope scope = default) =>
        Manager.GetSectionAsync(Section, scope).AsTask().GetAwaiter().GetResult().Fields;

    /// <summary>The section's options as a scope sees them.</summary>
    public async Task<ShopOptions> ShopForAsync(SettingScope scope) => (await Manager.ForAsync(scope)).Get<ShopOptions>(Section);

    public ListLogger<T> Log<T>() => (ListLogger<T>)_services.GetRequiredService<ILogger<T>>();

    public Task LoadAsync() => _services.LoadNucleusSettingsAsync();

    public Task SaveAsync(string name, string? value, SettingScope scope = default) =>
        Manager.SaveAsync(Section, [new SettingChange(Path(name), value)], scope);

    /// <summary>Starts the refresh, as a host does.</summary>
    public async Task<IHostedService> StartRefreshAsync()
    {
        IHostedService service = _services.GetServices<IHostedService>().Single();
        await service.StartAsync(CancellationToken.None);

        // A background service's loop starts on the thread pool, so the clock is only safe to move
        // once the loop has asked it for its timer.
        if (_services.GetRequiredService<IOptions<NucleusSettingsOptions>>().Value.RefreshInterval > TimeSpan.Zero)
            await Time.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        return service;
    }

    /// <summary>The section's rows in every scope, read straight from the database.</summary>
    public async Task<IList<Setting>> StoredAsync()
    {
        string prefix = Section + ":";
        return await _database.LoadAsync<Setting>(setting => setting.Name!.StartsWith(prefix));
    }

    /// <summary>Writes a row behind the package's back, as another instance or a hand edit does.</summary>
    public Task WriteDirectlyAsync(SettingScope scope, string name, string value, string? application = null)
    {
        string scopeKey = scope.Kind == SettingScopeKind.Application ? (application ?? Application).ToLowerInvariant() : scope.Key;
        return _database.SaveAsync(new Setting
        {
            ScopeKind = scope.Kind,
            ScopeKey = scopeKey,
            Name = Path(name),
            UniqueKey = Setting.KeyFor(scope.Kind, scopeKey, Path(name)),
            Value = value,
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IHostedService service in _services.GetServices<IHostedService>())
            await service.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();

        // The section's name is the test's own, so this is every row it wrote, in any scope.
        string prefix = Section + ":";
        await _database.DeleteWhereAsync<Setting>(setting => setting.Name!.StartsWith(prefix));
    }
}
