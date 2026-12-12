namespace TFM.Nucleus.Data.Settings.Tests;

// The four scopes against a real database, once per provider.
public abstract partial class SettingsTests
{
    private static string NewName() => $"scope-{Guid.NewGuid():N}";

    // ---- Precedence -------------------------------------------------------------------------

    [SkippableFact]
    public async Task One_setting_holds_a_value_in_every_scope_and_the_most_specific_wins()
    {
        string named = NewName();
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host(options => options.NamedScopes.Add(named),
            otherSource: section => new() { [$"{section}:Greeting"] = "environment" });
        await host.LoadAsync();
        Assert.Equal("environment", host.Current.Greeting);

        await host.SaveAsync("Greeting", "database");
        Assert.Equal("database", host.Current.Greeting);

        await host.SaveAsync("Greeting", "application", SettingScope.Application);
        Assert.Equal("application", host.Current.Greeting);

        await host.SaveAsync("Greeting", "named", SettingScope.Named(named));
        Assert.Equal("named", host.Current.Greeting);

        await host.SaveAsync("Greeting", "user", SettingScope.User(user));
        Assert.Equal("named", host.Current.Greeting);
        Assert.Equal("user", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
        Assert.Equal("named", (await host.ShopForAsync(SettingScope.User(Guid.NewGuid()))).Greeting);

        Assert.Equal(4, (await host.StoredAsync()).Count);
        Assert.Equal(["application", "database", "named", "user"], (await host.StoredAsync()).Select(row => row.Value).Order());
    }

    [SkippableFact]
    public async Task Clearing_a_scope_reveals_the_next_one_down()
    {
        string named = NewName();
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host(options => options.NamedScopes.Add(named),
            otherSource: section => new() { [$"{section}:Greeting"] = "environment" });
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "database");
        await host.SaveAsync("Greeting", "application", SettingScope.Application);
        await host.SaveAsync("Greeting", "named", SettingScope.Named(named));
        await host.SaveAsync("Greeting", "user", SettingScope.User(user));

        await host.SaveAsync("Greeting", null, SettingScope.User(user));
        Assert.Equal("named", (await host.ShopForAsync(SettingScope.User(user))).Greeting);

        await host.SaveAsync("Greeting", null, SettingScope.Named(named));
        Assert.Equal("application", host.Current.Greeting);

        await host.SaveAsync("Greeting", null, SettingScope.Application);
        Assert.Equal("database", host.Current.Greeting);

        await host.SaveAsync("Greeting", null);
        Assert.Equal("environment", host.Current.Greeting);
        Assert.Empty(await host.StoredAsync());
    }

    [SkippableFact]
    public async Task Listed_named_scopes_layer_in_order_and_the_later_one_wins()
    {
        string first = NewName(), second = NewName();
        await using SettingsHost host = Host(options =>
        {
            options.NamedScopes.Add(first);
            options.NamedScopes.Add(second.ToUpperInvariant());
        });
        await host.WriteDirectlyAsync(SettingScope.Named(first), "Greeting", "first");
        await host.WriteDirectlyAsync(SettingScope.Named(first), "MaxLines", "11");
        await host.WriteDirectlyAsync(SettingScope.Named(second), "Greeting", "second");
        await host.WriteDirectlyAsync(SettingScope.Named(NewName()), "Greeting", "not listed");

        await host.LoadAsync();

        Assert.Equal("second", host.Current.Greeting);
        Assert.Equal(11, host.Current.MaxLines);
        Assert.Equal([SettingScope.Database, SettingScope.Application, SettingScope.Named(first), SettingScope.Named(second)], host.Manager.Scopes);
        Assert.Equal(1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task Another_applications_rows_are_not_this_applications()
    {
        string section = $"Shop{Guid.NewGuid():N}";
        await using SettingsHost ours = Host(section: section);
        await using SettingsHost theirs = Host(section: section);
        await ours.LoadAsync();
        await theirs.LoadAsync();

        await ours.SaveAsync("Greeting", "ours", SettingScope.Application);
        await theirs.SaveAsync("Greeting", "theirs", SettingScope.Application);
        await ours.SaveAsync("MaxLines", "7");
        await ours.Manager.ReloadAsync();
        await theirs.Manager.ReloadAsync();

        Assert.Equal("ours", ours.Current.Greeting);
        Assert.Equal("theirs", theirs.Current.Greeting);
        Assert.Equal(7, ours.Current.MaxLines);
        Assert.Equal(7, theirs.Current.MaxLines);
    }

    [SkippableFact]
    public async Task The_applications_name_ignores_case()
    {
        string section = $"Shop{Guid.NewGuid():N}", application = $"Test-{Guid.NewGuid():N}";
        await using SettingsHost writer = Host(section: section, application: application.ToUpperInvariant());
        await writer.LoadAsync();
        await writer.SaveAsync("Greeting", "ours", SettingScope.Application);

        SettingsHost reader = Host(section: section, application: application.ToLowerInvariant());
        await reader.LoadAsync();

        Assert.Equal("ours", reader.Current.Greeting);
    }

    // ---- Scopes read on demand --------------------------------------------------------------

    [SkippableFact]
    public async Task A_named_scope_the_application_does_not_list_is_read_on_demand_over_everything_else()
    {
        string listed = NewName(), tenant = NewName();
        await using SettingsHost host = Host(options => options.NamedScopes.Add(listed));
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "listed", SettingScope.Named(listed));
        await host.SaveAsync("MaxLines", "9", SettingScope.Named(listed));
        await host.SaveAsync("Greeting", "tenant", SettingScope.Named(tenant));

        ShopOptions shop = await host.ShopForAsync(SettingScope.Named(tenant));

        Assert.Equal("tenant", shop.Greeting);
        Assert.Equal(9, shop.MaxLines);
        Assert.Equal("listed", host.Current.Greeting);
        Assert.Equal("tenant", (await host.Manager.ForAsync(SettingScope.Named(tenant))).Configuration[host.Path("Greeting")]);
    }

    [SkippableFact]
    public async Task A_scopes_view_follows_the_process_and_the_other_sources()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "mine", SettingScope.User(user));
        Assert.Equal(10, (await host.ShopForAsync(SettingScope.User(user))).MaxLines);

        await host.SaveAsync("MaxLines", "33");
        ShopOptions shop = await host.ShopForAsync(SettingScope.User(user));

        Assert.Equal(33, shop.MaxLines);
        Assert.Equal("mine", shop.Greeting);
        Assert.Same(shop, await host.ShopForAsync(SettingScope.User(user)));
    }

    [SkippableFact]
    public async Task A_process_scope_asked_for_by_name_is_answered_from_the_snapshot()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "database");
        await host.SaveAsync("Greeting", "application", SettingScope.Application);
        int calls = host.Counter.Calls;

        Assert.Equal("database", (await host.ShopForAsync(SettingScope.Database)).Greeting);
        Assert.Equal("application", (await host.ShopForAsync(SettingScope.Application)).Greeting);
        Assert.Equal(calls, host.Counter.Calls);
    }

    // ---- The per-scope cache ----------------------------------------------------------------

    [SkippableFact]
    public async Task A_users_settings_are_read_once_and_then_kept()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.WriteDirectlyAsync(SettingScope.User(user), "Greeting", "mine");
        int calls = host.Counter.Calls;

        for (int i = 0; i < 25; i++)
            Assert.Equal("mine", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
        Assert.NotEmpty(host.Fields(SettingScope.User(user)));

        Assert.Equal(calls + 1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task Many_callers_asking_for_one_user_at_once_cost_one_query()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        int calls = host.Counter.Calls;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => host.ShopForAsync(SettingScope.User(user)))));

        Assert.Equal(calls + 1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task A_scope_read_on_demand_is_read_again_after_the_refresh_interval_and_not_before()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        Assert.Equal("hello", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
        await host.WriteDirectlyAsync(SettingScope.User(user), "Greeting", "edited elsewhere");
        int calls = host.Counter.Calls;

        host.Time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal("hello", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
        Assert.Equal(calls, host.Counter.Calls);

        host.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("edited elsewhere", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
        Assert.Equal(calls + 1, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task A_save_to_a_scope_refreshes_that_scope_and_no_other()
    {
        Guid saver = Guid.NewGuid(), bystander = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.ShopForAsync(SettingScope.User(saver));
        await host.ShopForAsync(SettingScope.User(bystander));
        await host.WriteDirectlyAsync(SettingScope.User(bystander), "Greeting", "edited elsewhere");

        await host.SaveAsync("Greeting", "mine", SettingScope.User(saver));

        Assert.Equal("mine", (await host.ShopForAsync(SettingScope.User(saver))).Greeting);
        int calls = host.Counter.Calls;
        Assert.Equal("hello", (await host.ShopForAsync(SettingScope.User(bystander))).Greeting);
        Assert.Equal("hello", host.Current.Greeting);
        Assert.Equal(calls, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task The_least_recently_used_scope_goes_when_there_are_too_many()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
        await using SettingsHost host = Host(options => options.ScopeCacheSize = 2);
        await host.LoadAsync();
        await host.ShopForAsync(SettingScope.User(first));
        await host.ShopForAsync(SettingScope.User(second));
        await host.ShopForAsync(SettingScope.User(first));
        int calls = host.Counter.Calls;

        await host.ShopForAsync(SettingScope.User(third));      // pushes out the second, the one used longest ago
        await host.ShopForAsync(SettingScope.User(first));
        Assert.Equal(calls + 1, host.Counter.Calls);

        await host.ShopForAsync(SettingScope.User(second));
        Assert.Equal(calls + 2, host.Counter.Calls);
    }

    [SkippableFact]
    public async Task A_read_on_demand_that_fails_is_reported_and_tried_again()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        host.Counter.Failing = true;

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.ShopForAsync(SettingScope.User(user)));
        Assert.Equal(SettingsErrorKind.Unavailable, ex.Kind);

        host.Counter.Failing = false;
        Assert.Equal("hello", (await host.ShopForAsync(SettingScope.User(user))).Greeting);
    }

    // ---- What a user may store --------------------------------------------------------------

    [SkippableTheory]
    [InlineData("MaxLines", "5")]      // not opened to users
    [InlineData("ApiKey", "s3cret")]   // a secret
    public async Task A_user_cannot_store_a_setting_that_is_not_opened_to_users(string name, string value)
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync(name, value, SettingScope.User(Guid.NewGuid())));

        Assert.Equal(SettingsErrorKind.NotUserEditable, ex.Kind);
        Assert.Empty(await host.StoredAsync());
    }

    [SkippableFact]
    public async Task A_user_sees_only_the_settings_opened_to_users_and_stores_values_below_them()
    {
        Guid user = Guid.NewGuid();
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("MaxLines", "44");

        await host.Manager.SaveAsync(host.Section,
        [
            new SettingChange(host.Path("Origins"), "https://mine.example"),
            new SettingChange(host.Path("Labels:front"), "Mine"),
        ], SettingScope.User(user));

        Assert.Equal(["Greeting", "Origins", "Labels:front"], host.Fields(SettingScope.User(user)).Select(field => field.Name));
        ShopOptions shop = await host.ShopForAsync(SettingScope.User(user));
        Assert.Equal(["https://mine.example"], shop.Origins);
        Assert.Equal("Mine", shop.Labels["front"]);
        Assert.Equal(44, shop.MaxLines);
        Assert.Empty(host.Current.Origins);

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.Manager.SaveAsync(host.Section,
            [new SettingChange(host.Path("Labels:token"), "hidden", IsSecret: true)], SettingScope.User(user)));
        Assert.Equal(SettingsErrorKind.NotUserEditable, ex.Kind);
    }

    [SkippableFact]
    public async Task A_users_value_is_validated_like_any_other()
    {
        await using SettingsHost host = Host();
        await host.LoadAsync();

        SettingsException ex = await Assert.ThrowsAsync<SettingsException>(() => host.SaveAsync("Greeting", "forbidden", SettingScope.User(Guid.NewGuid())));

        Assert.Equal(SettingsErrorKind.Validation, ex.Kind);
        Assert.Empty(await host.StoredAsync());
    }

    // ---- What an editor is told -------------------------------------------------------------

    [SkippableFact]
    public async Task A_field_says_which_scope_supplies_it_and_whether_a_more_specific_one_overrides_it()
    {
        string named = NewName();
        await using SettingsHost host = Host(options => options.NamedScopes.Add(named));
        await host.LoadAsync();
        await host.SaveAsync("Greeting", "database");
        await host.SaveAsync("Greeting", "named", SettingScope.Named(named));
        await host.SaveAsync("MaxLines", "12", SettingScope.Application);

        SettingField database = host.Field("Greeting");
        Assert.Equal("database", database.Value);
        Assert.True(database.IsStored);
        Assert.Equal(SettingScope.Database, database.Scope);
        Assert.Equal("Database", database.SourceName);
        Assert.Equal(SettingScope.Named(named), database.OverriddenBy);

        SettingField application = host.Field("Greeting", SettingScope.Application);
        Assert.Equal("database", application.Value);
        Assert.False(application.IsStored);
        Assert.Equal(SettingScope.Database, application.Scope);
        Assert.Equal(SettingScope.Named(named), application.OverriddenBy);

        SettingField top = host.Field("Greeting", SettingScope.Named(named));
        Assert.Equal("named", top.Value);
        Assert.True(top.IsStored);
        Assert.Equal($"Named: {named}", top.SourceName);
        Assert.Null(top.OverriddenBy);

        Assert.Null(host.Field("MaxLines").Value);
        Assert.Equal(SettingScope.Application, host.Field("MaxLines").OverriddenBy);
        Assert.Equal("12", host.Field("MaxLines", SettingScope.Application).Value);
    }

    [SkippableFact]
    public async Task A_value_is_validated_as_the_scope_it_is_saved_to_sees_it()
    {
        // A list is stored by index: the application's shorter list still shows the database's tail,
        // and a save is judged on what that scope would then read.
        await using SettingsHost host = Host();
        await host.LoadAsync();
        await host.SaveAsync("Origins", "https://a.example\nhttps://b.example");

        await host.SaveAsync("Origins", "https://z.example", SettingScope.Application);

        Assert.Equal(["https://z.example", "https://b.example"], host.Current.Origins);
        Assert.Equal("https://z.example\nhttps://b.example", host.Field("Origins", SettingScope.Application).Value);
        Assert.Equal("https://a.example\nhttps://b.example", host.Field("Origins").Value);
    }

    [SkippableFact]
    public async Task A_secret_can_differ_between_scopes_and_each_opens_only_as_its_own_row()
    {
        string named = NewName();
        await using SettingsHost host = Host(options => options.NamedScopes.Add(named));
        await host.LoadAsync();

        await host.SaveAsync("ApiKey", "database-key");
        await host.SaveAsync("ApiKey", "named-key", SettingScope.Named(named));

        Assert.Equal("named-key", host.Current.ApiKey);
        Assert.Equal("database-key", (await host.ShopForAsync(SettingScope.Database)).ApiKey);
        Assert.All(await host.StoredAsync(), row => Assert.StartsWith("enc:v1:", row.Value));
        Assert.Null(host.Field("ApiKey", SettingScope.Named(named)).Value);
    }
}
