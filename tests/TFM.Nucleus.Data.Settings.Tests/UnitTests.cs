using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TFM.Nucleus.Data.Settings.Tests.TestDoubles;

namespace TFM.Nucleus.Data.Settings.Tests;

public sealed class SettingProtectorTests
{
    private static readonly SettingProtector Protector = new(SettingsHost.Key);

    [Fact]
    public void A_value_round_trips_and_no_two_ciphertexts_match()
    {
        string first = Protector.Protect("app|shop:apikey", "s3cret");
        string second = Protector.Protect("app|shop:apikey", "s3cret");

        Assert.NotEqual(first, second);
        Assert.Equal("s3cret", Protector.Unprotect("app|shop:apikey", first));
        Assert.Equal("", Protector.Unprotect("k", Protector.Protect("k", "")));
    }

    [Fact]
    public void A_ciphertext_moved_to_another_row_does_not_decrypt()
    {
        string stored = Protector.Protect("app|shop:apikey", "s3cret");

        SettingsException ex = Assert.Throws<SettingsException>(() => Protector.Unprotect("app|shop:other", stored));

        Assert.Equal(SettingsErrorKind.DecryptFailed, ex.Kind);
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("enc:v1:not base64!")]
    [InlineData("enc:v1:AAAA")]
    public void A_value_that_is_not_a_ciphertext_is_a_decrypt_failure(string stored)
    {
        SettingsException ex = Assert.Throws<SettingsException>(() => Protector.Unprotect("k", stored));

        Assert.Equal(SettingsErrorKind.DecryptFailed, ex.Kind);
    }

    [Fact]
    public void A_tampered_ciphertext_is_refused()
    {
        // A character in the middle: the last ones before the padding carry bits that are not part of the value.
        char[] stored = Protector.Protect("k", "s3cret").ToCharArray();
        stored[20] = stored[20] == 'A' ? 'B' : 'A';

        Assert.Throws<SettingsException>(() => Protector.Unprotect("k", new string(stored)));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("c2hvcnQ=")]
    public void A_bad_key_is_invalid_configuration(string key)
    {
        SettingsException ex = Assert.Throws<SettingsException>(() => new SettingProtector(key));

        Assert.Equal(SettingsErrorKind.InvalidConfiguration, ex.Kind);
    }

    [Fact]
    public void No_key_is_allowed_until_a_secret_needs_it()
    {
        SettingProtector keyless = new(null);

        Assert.False(keyless.CanProtect);
        Assert.Equal(SettingsErrorKind.MissingEncryptionKey, Assert.Throws<SettingsException>(() => keyless.Protect("k", "v")).Kind);
    }
}

public sealed class RegistrationTests
{
    [Fact]
    public void Registering_twice_adds_one_source_one_service_and_one_section()
    {
        ConfigurationManager configuration = new();
        ServiceCollection services = new();

        services.AddNucleusSettings(configuration).AddSection<ShopOptions>("Shop");
        services.AddNucleusSettings(configuration).AddSection<ShopOptions>("shop:");

        Assert.Single(((IConfigurationBuilder)configuration).Sources.OfType<NucleusSettingsConfigurationSource>());
        Assert.Single(services, service => service.ImplementationType == typeof(SettingsRefreshService));
        Assert.Single(services, service => service.ImplementationInstance is SettingsSectionDescriptor);
    }

    [Fact]
    public void The_default_protector_is_the_encrypting_one_and_a_hosts_own_is_kept()
    {
        // The options bind from the host's configuration, so the container holds one.
        ConfigurationManager configuration = new();
        ServiceCollection defaults = new();
        defaults.AddSingleton<IConfiguration>(configuration);
        defaults.AddNucleusSettings(configuration, options => options.EncryptionKey = SettingsHost.Key);
        using ServiceProvider byDefault = defaults.BuildServiceProvider();

        ReversingProtector own = new();
        ServiceCollection hosts = new();
        hosts.AddSingleton<ISettingProtector>(own);
        hosts.AddNucleusSettings(new ConfigurationManager());
        using ServiceProvider withOwn = hosts.BuildServiceProvider();

        ISettingProtector encrypting = byDefault.GetRequiredService<ISettingProtector>();
        Assert.IsType<SettingProtector>(encrypting);
        Assert.True(encrypting.CanProtect);
        Assert.Same(own, withOwn.GetRequiredService<ISettingProtector>());
    }

    [Fact]
    public void The_source_is_added_last_so_it_wins()
    {
        ConfigurationManager configuration = new();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Shop:Greeting"] = "other" });

        new ServiceCollection().AddNucleusSettings(configuration);

        Assert.IsType<NucleusSettingsConfigurationSource>(((IConfigurationBuilder)configuration).Sources[^1]);
    }

    [Fact]
    public void The_packages_own_options_are_reserved()
    {
        NucleusSettingsOptions options = new();
        options.ReservedSections.Add("Bootstrap:Data");

        Assert.True(options.IsReserved("TFM:Nucleus:Settings:EncryptionKey"));
        Assert.True(options.IsReserved("tfm:nucleus:settings"));
        Assert.True(options.IsReserved("Bootstrap:Data:Server"));
        Assert.False(options.IsReserved("Bootstrap:DataExtra:Server"));
        Assert.False(options.IsReserved("TFM:Nucleus:SettingsEditor:Policy"));
    }

    [Fact]
    public void A_secret_is_named_by_property_at_any_depth()
    {
        SettingsSectionBuilder<ShopOptions> section = new();

        section.Secret(o => o.ApiKey).Secret(o => o.Freight.Rate);

        Assert.Contains("ApiKey", section.Secrets);
        Assert.Contains("Freight:Rate", section.Secrets);
        Assert.Throws<ArgumentException>(() => section.Secret(o => o.ToString()));
    }
}

public sealed class SettingTests
{
    [Fact]
    public void The_unique_key_ignores_case_and_differs_by_scope()
    {
        Assert.Equal(Setting.KeyFor(SettingScopeKind.Application, "App", "Shop:MaxLines"), Setting.KeyFor(SettingScopeKind.Application, "app", "SHOP:maxlines"));
        Assert.NotEqual(Setting.KeyFor(SettingScopeKind.Application, "x", "Shop:MaxLines"), Setting.KeyFor(SettingScopeKind.Named, "x", "Shop:MaxLines"));
        Assert.NotEqual(Setting.KeyFor(SettingScopeKind.Named, "x", "Shop:MaxLines"), Setting.KeyFor(SettingScopeKind.Named, "y", "Shop:MaxLines"));
    }

    [Theory]
    [InlineData(SettingScopeKind.Database, null, "Shop:A", "v")]
    [InlineData(SettingScopeKind.Database, "", "", "v")]
    [InlineData(SettingScopeKind.Database, "", "Shop:A", null)]
    [InlineData(SettingScopeKind.Database, "something", "Shop:A", "v")]
    [InlineData(SettingScopeKind.Named, "", "Shop:A", "v")]
    public void A_row_missing_a_part_is_refused(SettingScopeKind kind, string? scopeKey, string name, string? value)
    {
        Setting setting = new() { ScopeKind = kind, ScopeKey = scopeKey, Name = name, Value = value, UniqueKey = Setting.KeyFor(kind, scopeKey ?? "", name) };

        Assert.Equal(SettingsErrorKind.Validation, Assert.Throws<SettingsException>(setting.Validate).Kind);
    }

    [Fact]
    public void A_users_scope_never_holds_a_secret()
    {
        string user = Guid.NewGuid().ToString("D");
        Setting setting = new()
        {
            ScopeKind = SettingScopeKind.User, ScopeKey = user, Name = "Shop:ApiKey", Value = "enc:v1:abc", IsSecret = true,
            UniqueKey = Setting.KeyFor(SettingScopeKind.User, user, "Shop:ApiKey"),
        };

        Assert.Equal(SettingsErrorKind.NotUserEditable, Assert.Throws<SettingsException>(setting.Validate).Kind);
    }

    [Fact]
    public void A_secret_does_not_print_its_value()
    {
        Setting setting = new() { ScopeKind = SettingScopeKind.Database, ScopeKey = "", Name = "Shop:ApiKey", Value = "enc:v1:abc", IsSecret = true };

        Assert.DoesNotContain("abc", setting.ToString());
    }
}

public sealed class SettingScopeTests
{
    [Fact]
    public void The_default_is_the_database_and_names_ignore_case()
    {
        Assert.Equal(SettingScope.Database, default(SettingScope));
        Assert.Equal(SettingScopeKind.Database, default(SettingScope).Kind);
        Assert.Equal("", default(SettingScope).Key);
        Assert.Equal(SettingScope.Named("Staging"), SettingScope.Named(" staging "));
        Assert.NotEqual(SettingScope.Named("staging"), SettingScope.Named("production"));
        Assert.NotEqual(SettingScope.Application, SettingScope.Database);
    }

    [Fact]
    public void A_users_scope_is_their_id()
    {
        Guid id = Guid.NewGuid();

        Assert.Equal(id.ToString("D"), SettingScope.User(id).Key);
        Assert.Equal(SettingScope.User(id), SettingScope.User(new Person(id)));
        Assert.NotEqual(SettingScope.User(id), SettingScope.User(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(null, "database")]
    [InlineData("", "database")]
    [InlineData("Database", "database")]
    [InlineData("APPLICATION", "application")]
    [InlineData("named: Staging ", "named:staging")]
    public void A_scope_is_read_from_the_text_a_page_writes(string? text, string expected)
    {
        Assert.True(SettingScope.TryParse(text, out SettingScope scope));
        Assert.Equal(expected, scope.ToString());
    }

    [Theory]
    [InlineData("user:6f1e1d0c-6f0a-4a1c-9f8e-0a3a8f1f2b11")]   // a user's scope comes from who is signed in, never from text
    [InlineData("named:")]
    [InlineData("named:a|b")]
    [InlineData("elsewhere")]
    public void Text_that_names_no_scope_is_refused(string text)
    {
        Assert.False(SettingScope.TryParse(text, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a|b")]
    public void A_scope_name_must_be_usable(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => SettingScope.Named(name));
    }

    private sealed record Person(Guid ID) : IUser
    {
        public string Upn => "someone@example.org";
        public string? FirstName => null;
        public string? LastName => null;
        public string DisplayName => Upn;
    }
}

/// <summary>
/// Pins that the Nucleus object log and audit never carry a setting's value: a secret's would land
/// there as its ciphertext.
/// </summary>
public sealed class SettingLoggingTests
{
    [Fact]
    public void A_settings_value_is_logged_as_changed_never_as_its_text() =>
        Assert.True(ObjectSchema.Get<Setting>().GetProperty(nameof(Setting.Value)).AbbreviatedLogging);
}
