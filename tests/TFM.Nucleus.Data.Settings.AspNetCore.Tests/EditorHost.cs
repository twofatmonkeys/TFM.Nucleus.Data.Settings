using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Tests;

public sealed class ShopOptions
{
    [Display(Name = "Greeting text")]
    public string Greeting { get; set; } = "hello";

    [Range(1, 100)]
    public int MaxLines { get; set; } = 10;

    public bool Enabled { get; set; }

    public List<string> Origins { get; } = [];
}

public sealed class MailOptions
{
    public string? Host { get; set; }

    public string? ApiKey { get; set; }
}

/// <summary>
/// A host's own protector, written by hand: it needs no key and stores the value reversed, after a
/// prefix and the row's unique key.
/// </summary>
internal sealed class ReversingProtector : ISettingProtector
{
    public const string Prefix = "fake:";

    public bool CanProtect => true;

    public static string Reverse(string value)
    {
        char[] characters = value.ToCharArray();
        Array.Reverse(characters);
        return new string(characters);
    }

    public string Protect(string uniqueKey, string value) => $"{Prefix}{uniqueKey}:{Reverse(value)}";

    public string Unprotect(string uniqueKey, string stored)
    {
        string expected = $"{Prefix}{uniqueKey}:";
        if (!stored.StartsWith(expected, StringComparison.Ordinal))
            throw new SettingsException(SettingsErrorKind.DecryptFailed, $"The secret '{uniqueKey}' was stored for another row.");
        return Reverse(stored[expected.Length..]);
    }
}

/// <summary>
/// A real site with the editor in it: the test server, the real SQLite provider on a file of its
/// own in the temp folder, and a sign-in that reads who the caller is from a request header.
/// </summary>
internal sealed class EditorHost : IAsyncDisposable
{
    public const string Policy = "SettingsEditors";
    public const string UserHeader = "X-Test-User";
    public const string UserIdHeader = "X-Test-User-Id";
    public const string NamedScope = "staging";
    public const string Editor = "editor";
    public const string Visitor = "visitor";

    private readonly WebApplication _app;
    private readonly string _database;

    private EditorHost(WebApplication app, string database)
    {
        _app = app;
        _database = database;
    }

    public IServiceProvider Services => _app.Services;
    public ISettingsManager Manager => _app.Services.GetRequiredService<ISettingsManager>();
    public ShopOptions Shop => _app.Services.GetRequiredService<IOptionsMonitor<ShopOptions>>().CurrentValue;
    public MailOptions Mail => _app.Services.GetRequiredService<IOptionsMonitor<MailOptions>>().CurrentValue;

    /// <param name="environment">More values for the configuration source that stands in for the environment.</param>
    public static async Task<EditorHost> StartAsync(Action<NucleusSettingsEditorOptions>? configure = null, bool withPolicy = true,
        bool userSettings = true, ISettingProtector? protector = null, IDictionary<string, string?>? environment = null)
    {
        string database = Path.Combine(Path.GetTempPath(), $"nucleus-settings-editor-tests-{Guid.NewGuid():N}.db");
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shop:Greeting"] = "from the environment",
            // A host with a protector of its own configures no key.
            [$"{NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)}"] =
                protector is null ? Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()) : null,
        });
        if (environment is not null)
            builder.Configuration.AddInMemoryCollection(environment);
        if (protector is not null)
            builder.Services.AddSingleton(protector);

        builder.Services.AddRouting();
        builder.Services.AddNucleus();
        builder.Services.AddNucleusData();
        builder.Services.AddNucleusSqliteDataProvider(options => options.Database = database);
        builder.Services.AddOptions<ShopOptions>().BindConfiguration("Shop");
        builder.Services.AddOptions<MailOptions>().BindConfiguration("Mail");
        builder.Services.AddAuthentication(HeaderSignIn.SchemeName).AddScheme<AuthenticationSchemeOptions, HeaderSignIn>(HeaderSignIn.SchemeName, null);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy.RequireRole(Editor)));

        builder.AddNucleusSettings(settings => settings.NamedScopes.Add(NamedScope))
            .AddSection<ShopOptions>("Shop", shop =>
            {
                shop.Title("The shop");
                if (userSettings)
                    shop.UserEditable(o => o.Greeting);
            })
            .AddSection<MailOptions>("Mail", mail => mail.Secret(o => o.ApiKey).RequiresRestart())
            .AddEditor(editor =>
            {
                if (withPolicy)
                    editor.AuthorizationPolicy = Policy;
                configure?.Invoke(editor);
            });

        WebApplication app = builder.Build();
        await app.Services.GetRequiredService<IObjectDataManager>().InitializeDataProviderAsync();
        await app.Services.LoadNucleusSettingsAsync();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();

        // What a page of the host's own does with the user provider.
        app.MapGet("/whoami", async (IUserProvider users) =>
        {
            try
            {
                return Results.Text((await users.GetRequiredAsync()).DisplayName);
            }
            catch (UserRequiredException)
            {
                return Results.Empty;   // the challenge is already the response
            }
        });
        app.MapGet("/who/{id:guid}", async (Guid id, IUserProvider users) => Results.Text((await users.GetAsync(id))?.Upn ?? "nobody"));
        await app.StartAsync();
        return new EditorHost(app, database);
    }

    /// <summary>
    /// A client signed in as the given role, or anonymous when null. With an ID the sign-in carries
    /// a subject that is a Guid, which is what makes it a user to per-user settings.
    /// </summary>
    public HttpClient Client(string? role = Editor, Guid? user = null)
    {
        HttpClient client = _app.GetTestClient();
        if (role is not null)
            client.DefaultRequestHeaders.Add(UserHeader, role);
        if (user is { } id)
            client.DefaultRequestHeaders.Add(UserIdHeader, id.ToString());
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(_database)!, Path.GetFileName(_database) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A file the engine still holds is left for the temp folder's own clean-up.
            }
        }
    }

    /// <summary>Signs a request in as the role its header names. No header is an anonymous caller.</summary>
    private sealed class HeaderSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Header";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? role = Request.Headers[UserHeader];
            if (string.IsNullOrEmpty(role))
                return Task.FromResult(AuthenticateResult.NoResult());

            List<Claim> claims = [new Claim("name", $"The {role}"), new Claim("preferred_username", $"{role}@example.org"), new Claim(ClaimTypes.Role, role)];
            if (Request.Headers[UserIdHeader].ToString() is { Length: > 0 } id)
                claims.Add(new Claim("sub", id));
            ClaimsIdentity identity = new(claims, SchemeName, "name", ClaimTypes.Role);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
