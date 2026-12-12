using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Settings.Sample.Components;
using TFM.Nucleus;
using TFM.Nucleus.Data;
using TFM.Nucleus.Data.Settings;

// A site with its settings in a SQLite file under App_Data. Run it, open /, and change a setting:
// GET /current shows what the options classes hold now.

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
string appData = Directory.CreateDirectory(Path.Combine(builder.Environment.ContentRootPath, "App_Data")).FullName;

// The values a deployment would put in its environment: what the stored settings override.
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Shop:Greeting"] = "Hello from the environment",
    ["Shop:MaxLines"] = "20",
});

// The one secret that stays outside the database. A real site sets it in its environment; the
// sample makes one on first run and keeps it beside the database, so stored secrets still open.
string keyFile = Path.Combine(appData, "sample-encryption-key.txt");
if (!File.Exists(keyFile))
    File.WriteAllText(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
builder.Configuration[$"{NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)}"] = File.ReadAllText(keyFile).Trim();

builder.Services.AddNucleus();
builder.Services.AddNucleusData();
builder.Services.AddNucleusSqliteDataProvider(options => options.Database = Path.Combine(appData, "settings-sample.db"));

builder.Services.AddOptions<ShopOptions>().BindConfiguration("Shop").ValidateDataAnnotations();
builder.Services.AddOptions<MailOptions>().BindConfiguration("Mail");

// The sample signs every visitor in as one demonstration user and lets them administer too. A real
// site has its own sign-in and names a policy that means "administrators".
const string EditorsPolicy = "SettingsEditors";
builder.Services.AddAuthentication(DemoSignIn.SchemeName).AddScheme<AuthenticationSchemeOptions, DemoSignIn>(DemoSignIn.SchemeName, null);
builder.Services.AddAuthorization(options => options.AddPolicy(EditorsPolicy, policy => policy.RequireAuthenticatedUser()));

// After AddNucleusData and after every other configuration source, so the stored value wins.
// "promotion" is a named scope this site reads: its values win over the application's and the
// database's. The greeting is opened to users, so each can store one of their own.
builder.AddNucleusSettings(settings => settings.NamedScopes.Add("promotion"))
    .AddSection<ShopOptions>("Shop", shop => shop.Title("Shop").UserEditable(o => o.Greeting))
    .AddSection<MailOptions>("Mail", mail => mail.Title("Mail").Secret(o => o.ApiKey).RequiresRestart())
    .AddEditor(editor => editor.AuthorizationPolicy = EditorsPolicy);

builder.Services.AddRazorPages();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

WebApplication app = builder.Build();

// Create the tables, then load the stored settings before anything reads an option.
await app.Services.GetRequiredService<IObjectDataManager>().InitializeDataProviderAsync();
await app.Services.LoadNucleusSettingsAsync();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapControllers();
app.MapRazorPages();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapGet("/current", async (IOptionsMonitor<ShopOptions> shop, IOptionsMonitor<MailOptions> mail, IUserProvider users, ISettingsManager settings) =>
{
    // What the application reads, and what the signed-in user reads: their own values over it.
    IUser? user = users.Get();
    ShopOptions? mine = user is null ? null : (await settings.ForAsync(SettingScope.User(user))).Get<ShopOptions>("Shop");
    return new
    {
        Shop = shop.CurrentValue,
        Mail = new { mail.CurrentValue.From, mail.CurrentValue.Host, ApiKeySet = !string.IsNullOrEmpty(mail.CurrentValue.ApiKey) },
        User = user?.DisplayName,
        GreetingForUser = mine?.Greeting,
    };
});

app.Run();

/// <summary>Signs every request in as one demonstration user, whose subject is a Guid as a user's ID must be.</summary>
internal sealed class DemoSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Demo";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        ClaimsIdentity identity = new(
        [
            new Claim("sub", "6f1e1d0c-6f0a-4a1c-9f8e-0a3a8f1f2b11"),
            new Claim("preferred_username", "brenda@example.org"),
            new Claim("name", "Brenda Keeper"),
        ], SchemeName, "name", ClaimTypes.Role);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

public enum ShopMode
{
    Open,
    Closed,
}

public sealed class ShopOptions
{
    [Display(Name = "Greeting", Description = "Shown at the top of every page.")]
    public string Greeting { get; set; } = "Hello";

    [Range(1, 100)]
    [Display(Name = "Lines per cart")]
    public int MaxLines { get; set; } = 10;

    public bool AcceptOrders { get; set; } = true;

    public ShopMode Mode { get; set; }

    public TimeSpan CartLifetime { get; set; } = TimeSpan.FromMinutes(30);

    public List<string> AllowedOrigins { get; } = [];

    public FreightOptions Freight { get; } = new();
}

public sealed class FreightOptions
{
    public decimal FlatRate { get; set; } = 9.5m;
}

public sealed class MailOptions
{
    public string From { get; set; } = "shop@example.com";

    public string? Host { get; set; }

    public string? ApiKey { get; set; }
}
