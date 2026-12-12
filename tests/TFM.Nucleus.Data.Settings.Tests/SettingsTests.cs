using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using TFM.Nucleus.Data.Settings.Tests.TestDoubles;

namespace TFM.Nucleus.Data.Settings.Tests;

/// <summary>What the package does against a real database, once per provider.</summary>
public abstract partial class SettingsTests(DatabaseFixture fixture)
{
    private SettingsHost Host(Action<NucleusSettingsOptions>? configure = null, string? section = null,
        Func<string, Dictionary<string, string?>>? otherSource = null, string? application = null,
        Action<IServiceCollection>? hostServices = null)
    {
        section ??= $"Shop{Guid.NewGuid():N}";
        return new SettingsHost(fixture.RequireManager(), configure, section, otherSource?.Invoke(section), application, hostServices);
    }

    /// <summary>A host with no encryption key and a protector of its own.</summary>
    private SettingsHost HostWith(ReversingProtector protector, string? section = null, bool lenient = false) =>
        Host(options =>
        {
            options.EncryptionKey = null;
            options.ContinueWhenUnavailable = lenient;
        }, section, hostServices: services => services.AddSingleton<ISettingProtector>(protector));

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition(), "The condition did not become true within five seconds.");
    }

    // ---- Precedence -------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_stored_value_wins_over_another_source_once_loaded()
    {
        await using SettingsHost host = Host(otherSource: section => new() { [$"{section}:Greeting"] = "from the environment" });
        await host.WriteDirectlyAsync(SettingScope.Database, "Greeting", "from the database");

        Assert.Equal("from the environment", host.Configuration[host.Path("Greeting")]);
        await host.LoadAsync();

        Assert.Equal("from the database", host.Configuration[host.Path("Greeting")]);
        Assert.Equal("from the database", host.Current.Greeting);
    }

    [SkippableFact]
    public async Task A_save_reaches_an_options_monitor_at_once_and_a_clear_returns_the_other_source()
    {
        await using SettingsHost host = Host(otherSource: section => new() { [$"{section}:MaxLines"] = "20" });
        await host.LoadAsync();
        Assert.Equal(20, host.Current.MaxLines);

        await host.SaveAsync("MaxLines", "35");
        Assert.Equal(35, host.Current.MaxLines);
        Assert.Equal(SettingSource.Database, host.Field("MaxLines").Source);
        Assert.True(host.Field("MaxLines").IsStored);

        await host.SaveAsync("MaxLines", null);
        Assert.Equal(20, host.Current.MaxLines);
        Assert.Equal(SettingSource.Configuration, host.Field("MaxLines").Source);
        Assert.Equal("Memory", host.Field("MaxLines").SourceName);
        Assert.Empty(await host.StoredAsync());
    }

    [SkippableFact]
    public async Task A_setting_no_source_sets_reports_the_class_default()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        SettingField greeting = host.Field("Greeting");
        Assert.Equal(SettingSource.Default, greeting.Source);
        Assert.Null(greeting.Value);
        Assert.Equal("hello", greeting.DefaultValue);
        Assert.Equal("Greeting text", greeting.Label);
        Assert.Equal("Shown at the door.", greeting.Description);
        Assert.Equal("9.5", host.Field("Freight:Rate").DefaultValue);
        Assert.Equal("00:00:30", host.Field("Timeout").DefaultValue);
        Assert.Equal(["Open", "Closed"], host.Field("Mode").Choices);
    }

    // ---- Caching ----------------------------------------------------------------------------

    [SkippableFact]
    public async Task Reads_binds_and_editor_views_never_reach_the_database()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "cached");
        int calls = host.Counter.Calls;

        for (int i = 0; i < 50; i++)
        {
            Assert.Equal("cached", host.Configuration[host.Path("Greeting")]);
            Assert.Equal("cached", host.Current.Greeting);
            Assert.Equal("cached", host.Field("Greeting").Value);
            Assert.NotEmpty(host.Manager.Sections);
        }

        Assert.Equal(calls, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task The_first_load_is_one_query_and_a_second_asks_nothing()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();
        Assert.Equal(1, host.Counter.Calls);

        await host.LoadAsync();
        Assert.Equal(1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task A_change_made_elsewhere_arrives_at_the_refresh_and_not_before()
    {
        await using SettingsHost host = Host();
        await host.StartRefreshAsync();
        Assert.True(host.Manager.IsLoaded);
        int calls = host.Counter.Calls;

        await host.WriteDirectlyAsync(SettingScope.Database, "Greeting", "edited elsewhere");
        host.Time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(100);
        Assert.Equal("hello", host.Current.Greeting);
        Assert.Equal(calls, host.Counter.Calls);

        host.Time.Advance(TimeSpan.FromMinutes(1));
        await EventuallyAsync(() => host.Current.Greeting == "edited elsewhere");
        Assert.Equal(calls + 1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task A_refresh_that_finds_nothing_new_raises_no_reload()
    {
        await using SettingsHost host = Host();
        await host.SaveAsyncAfterLoad("Greeting", "steady");
        await host.StartRefreshAsync();
        int calls = host.Counter.Calls;
        int reloads = 0;
        using IDisposable watch = ChangeToken.OnChange(((Microsoft.Extensions.Configuration.IConfiguration)host.Configuration).GetReloadToken, () => Interlocked.Increment(ref reloads));

        host.Time.Advance(TimeSpan.FromMinutes(5));
        await EventuallyAsync(() => host.Counter.Calls == calls + 1);
        await Task.Delay(100);

        Assert.Equal(0, Volatile.Read(ref reloads));
    }

    [SkippableFact]
    public async Task A_refresh_that_fails_keeps_what_is_loaded_and_the_next_one_recovers()
    {
        await using SettingsHost host = Host();
        await host.SaveAsyncAfterLoad("Greeting", "kept");
        await host.StartRefreshAsync();

        host.Counter.Failing = true;
        int calls = host.Counter.Calls;
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await EventuallyAsync(() => host.Counter.Calls > calls);
        await EventuallyAsync(() => host.Log<SettingsRefreshService>().OfLevel(LogLevel.Warning).Any());
        Assert.Equal("kept", host.Current.Greeting);

        host.Counter.Failing = false;
        await host.WriteDirectlyAsync(SettingScope.Database, "MaxLines", "44");
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await EventuallyAsync(() => host.Current.MaxLines == 44);
    }

    [SkippableFact]
    public async Task A_refresh_interval_of_zero_never_refreshes()
    {
        await using SettingsHost host = Host(options => options.RefreshInterval = TimeSpan.Zero);
        await host.StartRefreshAsync();
        int calls = host.Counter.Calls;

        host.Time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(100);

        Assert.Equal(calls, host.Counter.Calls);
    }

    // ---- Startup ----------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_first_load_that_fails_stops_the_host()
    {
        await using SettingsHost host = Host();
        host.Counter.Failing = true;

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(host.LoadAsync);

        Assert.Equal(SettingsErrorKind.Unavailable, ex.Kind);
        Assert.IsType<DatabaseException>(ex.InnerException);
        Assert.False(host.Manager.IsLoaded);
        host.Counter.Failing = false;
    }

    [SkippableFact]
    public async Task A_first_load_that_fails_is_logged_once_when_the_host_may_continue()
    {
        await using SettingsHost host = Host(options => options.ContinueWhenUnavailable = true,
            otherSource: section => new() { [$"{section}:Greeting"] = "from the environment" });
        host.Counter.Failing = true;

        await host.LoadAsync();

        Assert.False(host.Manager.IsLoaded);
        Assert.Equal("from the environment", host.Current.Greeting);
        Assert.Single(host.Log<SettingsManager>().OfLevel(LogLevel.Error));
        host.Counter.Failing = false;
    }

    // ---- Secrets ----------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_secret_is_encrypted_at_rest_readable_by_the_application_and_never_shown()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        await host.SaveAsync("ApiKey", "s3cret-value");

        Setting row = Assert.Single(await host.StoredAsync());
        Assert.True(row.IsSecret);
        Assert.StartsWith("enc:v1:", row.Value);
        Assert.DoesNotContain("s3cret-value", row.Value);
        Assert.Equal("s3cret-value", host.Current.ApiKey);

        SettingField field = host.Field("ApiKey");
        Assert.True(field.IsSecret);
        Assert.True(field.HasValue);
        Assert.Null(field.Value);
        Assert.Null(field.DefaultValue);
    }

    [SkippableFact]
    public async Task A_secret_another_application_can_read_only_with_the_same_key()
    {
        string section = $"Shop{Guid.NewGuid():N}";
        await using SettingsHost writer = Host(section: section);
        await writer.LoadAsync();
        await writer.SaveAsync("ApiKey", "s3cret-value");

        string otherKey = Convert.ToBase64String(new byte[32]);
        SettingsHost reader = Host(options => options.EncryptionKey = otherKey, section);
        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(reader.LoadAsync);
        Assert.Equal(SettingsErrorKind.DecryptFailed, ex.Kind);

        SettingsHost keyless = Host(options => options.EncryptionKey = null, section);
        ex = await Assert.ThrowsAsync<SettingsException>(keyless.LoadAsync);
        Assert.Equal(SettingsErrorKind.MissingEncryptionKey, ex.Kind);

        SettingsHost lenient = Host(options => { options.EncryptionKey = otherKey; options.ContinueWhenUnavailable = true; }, section);
        await lenient.LoadAsync();
        Assert.True(lenient.Manager.IsLoaded);
        Assert.Null(lenient.Current.ApiKey);
    }

    [SkippableFact]
    public async Task A_secret_is_refused_without_a_key_and_nothing_is_written()
    {
        await using SettingsHost host = Host(options => options.EncryptionKey = null);
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync("ApiKey", "s3cret-value"));

        Assert.Equal(SettingsErrorKind.MissingEncryptionKey, ex.Kind);
        Assert.Empty(await host.StoredAsync());
    }

    [SkippableFact]
    public async Task A_key_that_is_not_32_bytes_is_reported_as_configuration()
    {
        await using SettingsHost host = Host(options => options.EncryptionKey = "c2hvcnQ=");
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync("ApiKey", "s3cret-value"));

        Assert.Equal(SettingsErrorKind.InvalidConfiguration, ex.Kind);
    }

    [SkippableFact]
    public async Task A_hosts_protector_round_trips_a_secret_with_no_key_configured()
    {
        ReversingProtector protector = new();
        string section = $"Shop{Guid.NewGuid():N}";
        await using SettingsHost host = HostWith(protector, section);
        await host.LoadAsync();

        await host.SaveAsync("ApiKey", "s3cret-value");

        Setting row = Assert.Single(await host.StoredAsync());
        Assert.True(row.IsSecret);
        Assert.Equal($"{ReversingProtector.Prefix}{row.UniqueKey}:{ReversingProtector.Reverse("s3cret-value")}", row.Value);
        Assert.DoesNotContain("s3cret-value", row.Value);
        Assert.Equal(row.UniqueKey, Assert.Single(protector.Protected));
        Assert.Equal("s3cret-value", host.Current.ApiKey);

        SettingField field = host.Field("ApiKey");
        Assert.True(field.IsSecret);
        Assert.True(field.HasValue);
        Assert.Null(field.Value);

        // Another instance with the same protector reads it from the database.
        SettingsHost reader = HostWith(new ReversingProtector(), section);
        await reader.LoadAsync();
        Assert.Equal("s3cret-value", reader.Current.ApiKey);
    }

    [SkippableFact]
    public async Task A_hosts_protector_that_cannot_protect_refuses_the_save_and_nothing_is_written()
    {
        await using SettingsHost host = HostWith(new ReversingProtector { CanProtect = false });
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync("ApiKey", "s3cret-value"));

        Assert.Equal(SettingsErrorKind.MissingEncryptionKey, ex.Kind);
        Assert.Empty(await host.StoredAsync());
    }

    [SkippableFact]
    public async Task A_hosts_protector_that_throws_is_a_decrypt_failure_and_a_lenient_load_leaves_the_secret_out()
    {
        string section = $"Shop{Guid.NewGuid():N}";
        await using SettingsHost writer = HostWith(new ReversingProtector(), section);
        await writer.LoadAsync();
        await writer.SaveAsync("ApiKey", "s3cret-value");

        InvalidOperationException down = new("The key store is down.");
        SettingsHost strict = HostWith(new ReversingProtector { Failure = down }, section);
        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(strict.LoadAsync);
        Assert.Equal(SettingsErrorKind.DecryptFailed, ex.Kind);
        Assert.Same(down, ex.InnerException);
        Assert.DoesNotContain("s3cret-value", ex.Message);

        SettingsHost lenient = HostWith(new ReversingProtector { Failure = down }, section, lenient: true);
        await lenient.LoadAsync();
        Assert.True(lenient.Manager.IsLoaded);
        Assert.Null(lenient.Current.ApiKey);
    }

    // ---- Validation -------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData("MaxLines", "many")]       // does not bind
    [InlineData("MaxLines", "500")]        // breaks [Range]
    [InlineData("Greeting", "forbidden")]  // breaks the registered IValidateOptions
    [InlineData("Mode", "Sideways")]       // not a member of the enum
    public async Task A_value_its_options_class_refuses_is_not_saved(string name, string value)
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync(name, value));

        Assert.Equal(SettingsErrorKind.Validation, ex.Kind);
        Assert.NotEmpty(ex.Errors);
        Assert.Empty(await host.StoredAsync());
        Assert.Equal(SettingSource.Default, host.Field(name).Source);
    }

    [SkippableFact]
    public async Task One_refused_value_stops_the_whole_save()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        await Assert.ThrowsAsync<SettingsException>(() => host.Manager.SaveAsync(host.Section,
            [new SettingChange(host.Path("Greeting"), "fine"), new SettingChange(host.Path("MaxLines"), "500")]));

        Assert.Empty(await host.StoredAsync());
        Assert.Equal("hello", host.Current.Greeting);
    }

    [SkippableFact]
    public async Task A_path_that_is_reserved_or_outside_the_section_is_refused()
    {
        await using SettingsHost host = Host(options => options.ReservedSections.Add("Bootstrap"));
        await host.LoadAsync();

        SettingsException outside = await Assert.ThrowsAsync<SettingsException>(() =>
            host.Manager.SaveAsync(host.Section, [new SettingChange("Elsewhere:Greeting", "x")]));
        Assert.Equal(SettingsErrorKind.Validation, outside.Kind);

        SettingsException unknown = await Assert.ThrowsAsync<SettingsException>(() =>
            host.Manager.SaveAsync("Bootstrap", [new SettingChange("Bootstrap:Server", "x")]));
        Assert.Equal(SettingsErrorKind.UnknownSection, unknown.Kind);
        await Assert.ThrowsAsync<SettingsException>(async () => await host.Manager.GetSectionAsync("Bootstrap"));
    }

    [SkippableFact]
    public async Task A_stored_row_under_a_reserved_section_is_ignored()
    {
        string section = $"Shop{Guid.NewGuid():N}";
        await using SettingsHost host = Host(options => options.ReservedSections.Add(section), section: section);
        await host.WriteDirectlyAsync(SettingScope.Database, "Greeting", "smuggled");

        await host.LoadAsync();

        Assert.Null(host.Configuration[host.Path("Greeting")]);
        Assert.Single(host.Log<SettingsManager>().OfLevel(LogLevel.Warning));
        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync("Greeting", "x"));
        Assert.Equal(SettingsErrorKind.ReservedKey, ex.Kind);
    }

    // ---- Shapes -----------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_list_is_stored_by_index_and_a_shorter_one_leaves_no_tail()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        await host.SaveAsync("Origins", "https://a.example\n https://b.example \n\nhttps://c.example");
        Assert.Equal(["https://a.example", "https://b.example", "https://c.example"], host.Current.Origins);
        Assert.Equal(3, (await host.StoredAsync()).Count);
        Assert.Equal("https://a.example\nhttps://b.example\nhttps://c.example", host.Field("Origins").Value);

        await host.SaveAsync("Origins", "https://z.example");
        Assert.Equal(["https://z.example"], host.Current.Origins);
        Assert.Single(await host.StoredAsync());

        await host.SaveAsync("Origins", null);
        Assert.Empty(host.Current.Origins);
        Assert.Empty(await host.StoredAsync());
        Assert.False(host.Field("Origins").IsStored);
    }

    [SkippableFact]
    public async Task Every_kind_of_value_is_saved_and_bound()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        await host.Manager.SaveAsync(host.Section,
        [
            new SettingChange(host.Path("Enabled"), "true"),
            new SettingChange(host.Path("Mode"), "Closed"),
            new SettingChange(host.Path("Timeout"), "00:02:00"),
            new SettingChange(host.Path("Freight:Rate"), "12.75"),
        ]);

        ShopOptions shop = host.Current;
        Assert.True(shop.Enabled);
        Assert.Equal(ShopMode.Closed, shop.Mode);
        Assert.Equal(TimeSpan.FromMinutes(2), shop.Timeout);
        Assert.Equal(12.75m, shop.Freight.Rate);
        Assert.Equal(SettingFieldKind.Decimal, host.Field("Freight:Rate").Kind);
        Assert.Equal(4, (await host.StoredAsync()).Count);
    }

    [SkippableFact]
    public async Task A_path_that_is_no_property_is_a_raw_setting_and_can_be_a_secret()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        await host.Manager.SaveAsync(host.Section,
        [
            new SettingChange(host.Path("Labels:front"), "Welcome"),
            new SettingChange(host.Path("Labels:token"), "hidden", IsSecret: true),
        ]);

        Assert.Equal("Welcome", host.Current.Labels["front"]);
        Assert.Equal("hidden", host.Current.Labels["token"]);
        SettingField front = host.Field("Labels:front");
        Assert.Equal(SettingFieldKind.Raw, front.Kind);
        Assert.Equal("Welcome", front.Value);
        SettingField token = host.Field("Labels:token");
        Assert.True(token.IsSecret);
        Assert.Null(token.Value);
    }

    [SkippableFact]
    public async Task Saving_the_value_already_stored_writes_nothing()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "same");
        DateTimeOffset? stamp = (await host.StoredAsync()).Single().Timestamp;

        await host.SaveAsync("Greeting", "same");

        Assert.Equal(stamp, (await host.StoredAsync()).Single().Timestamp);
    }
}

internal static class SettingsHostExtensions
{
    public static async Task SaveAsyncAfterLoad(this SettingsHost host, string name, string value)
    {
        await host.LoadAsync();
        await host.SaveAsync(name, value);
    }
}
