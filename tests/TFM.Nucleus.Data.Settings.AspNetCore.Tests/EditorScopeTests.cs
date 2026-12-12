using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TFM.Nucleus.Data.Settings.AspNetCore.Editor;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Tests;

public sealed class EditorScopeTests
{
    private const string Api = "/settings/_manage";
    private const string Me = "/settings/_me";

    private static HttpRequestMessage Post(string url, string key, string? value, bool secret = false, bool withHeader = true)
    {
        HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { changes = new[] { new { key, value, isSecret = secret } } }),
        };
        if (withHeader)
            request.Headers.Add(NucleusSettingsEditorOptions.RequestHeader, "1");
        return request;
    }

    private static JsonElement Field(JsonElement view, string name) =>
        view.GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("name").GetString() == name);

    // ---- The administrators' API ------------------------------------------------------------

    [Fact]
    public async Task The_scopes_the_application_reads_are_offered_widest_first()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        JsonElement list = await host.Client().GetFromJsonAsync<JsonElement>(Api);

        Assert.Equal(["database", "application", "named:staging"], list.GetProperty("scopes").EnumerateArray().Select(s => s.GetProperty("value").GetString()));
        Assert.Equal(["Database", "Application", "Named: staging"], list.GetProperty("scopes").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task One_setting_is_saved_in_each_scope_and_each_scope_reports_its_own()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post($"{Api}/section?name=Shop", "Shop:Greeting", "database"))).StatusCode);
        Assert.Equal("database", host.Shop.Greeting);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post($"{Api}/section?name=Shop&scope=application", "Shop:Greeting", "application"))).StatusCode);
        Assert.Equal("application", host.Shop.Greeting);
        HttpResponseMessage named = await client.SendAsync(Post($"{Api}/section?name=Shop&scope=named:Staging", "Shop:Greeting", "named"));
        Assert.Equal("named", host.Shop.Greeting);

        JsonElement top = Field(await named.Content.ReadFromJsonAsync<JsonElement>(), "Greeting");
        Assert.Equal("named", top.GetProperty("value").GetString());
        Assert.Equal("Named: staging", top.GetProperty("sourceName").GetString());
        Assert.Equal(JsonValueKind.Null, top.GetProperty("overriddenBy").ValueKind);

        JsonElement view = await client.GetFromJsonAsync<JsonElement>($"{Api}/section?name=Shop");
        JsonElement bottom = Field(view, "Greeting");
        Assert.Equal("Database", view.GetProperty("scope").GetProperty("kind").GetString());
        Assert.Equal("database", bottom.GetProperty("value").GetString());
        Assert.True(bottom.GetProperty("isStored").GetBoolean());
        Assert.Equal("Named: staging", bottom.GetProperty("overriddenBy").GetProperty("displayName").GetString());
    }

    [Theory]
    [InlineData("elsewhere")]
    [InlineData("named:")]
    [InlineData("user:6f1e1d0c-6f0a-4a1c-9f8e-0a3a8f1f2b11")]   // an administrator's page never names a user
    public async Task A_scope_that_is_not_one_is_refused(string scope)
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Api}/section?name=Shop&scope={scope}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Post($"{Api}/section?name=Shop&scope={scope}", "Shop:Greeting", "x"))).StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
    }

    [Fact]
    public async Task A_named_scope_the_application_does_not_list_can_still_be_edited_and_changes_nothing_here()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client();

        HttpResponseMessage saved = await client.SendAsync(Post($"{Api}/section?name=Shop&scope=named:tenant-a", "Shop:Greeting", "tenant"));

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
        Assert.Equal("tenant", (await host.Manager.ForAsync(SettingScope.Named("tenant-a"))).Get<ShopOptions>("Shop").Greeting);
    }

    // ---- A user's own settings --------------------------------------------------------------

    [Fact]
    public async Task Nobody_signed_in_reaches_nothing_and_neither_does_a_sign_in_that_is_not_a_user()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        foreach (HttpClient client in new[] { host.Client(role: null), host.Client(EditorHost.Visitor) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Me)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Me}/section?name=Shop")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Me}/assets/settings-editor.js")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post($"{Me}/section?name=Shop", "Shop:Greeting", "x"))).StatusCode);
        }
    }

    [Fact]
    public async Task A_user_stores_a_value_of_their_own_without_the_administrators_policy()
    {
        Guid brenda = Guid.NewGuid(), colin = Guid.NewGuid();
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient hers = host.Client(EditorHost.Visitor, brenda), his = host.Client(EditorHost.Visitor, colin);

        JsonElement list = await hers.GetFromJsonAsync<JsonElement>(Me);
        Assert.Equal(["Shop"], list.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Empty(list.GetProperty("scopes").EnumerateArray());

        HttpResponseMessage saved = await hers.SendAsync(Post($"{Me}/section?name=Shop", "Shop:Greeting", "hers"));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        JsonElement view = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["Greeting"], view.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("hers", Field(view, "Greeting").GetProperty("value").GetString());
        Assert.Equal("User", Field(view, "Greeting").GetProperty("sourceName").GetString());

        Assert.Equal("from the environment", Field(await his.GetFromJsonAsync<JsonElement>($"{Me}/section?name=Shop"), "Greeting").GetProperty("value").GetString());
        Assert.Equal("from the environment", host.Shop.Greeting);
        Assert.Equal("hers", (await host.Manager.ForAsync(SettingScope.User(brenda))).Get<ShopOptions>("Shop").Greeting);
        Assert.Equal(HttpStatusCode.Forbidden, (await hers.GetAsync(Api)).StatusCode);
    }

    [Fact]
    public async Task A_user_cannot_point_their_page_at_another_scope_or_another_user()
    {
        Guid brenda = Guid.NewGuid(), colin = Guid.NewGuid();
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient hers = host.Client(EditorHost.Editor, brenda);

        await hers.SendAsync(Post($"{Me}/section?name=Shop&scope=database&user={colin}", "Shop:Greeting", "hers"));
        JsonElement view = await hers.GetFromJsonAsync<JsonElement>($"{Me}/section?name=Shop&scope=application");

        Assert.Equal("User", view.GetProperty("scope").GetProperty("kind").GetString());
        Assert.Equal(brenda.ToString("D"), view.GetProperty("scope").GetProperty("key").GetString());
        Assert.Equal("from the environment", host.Shop.Greeting);
        Assert.Equal("from the environment", (await host.Manager.ForAsync(SettingScope.User(colin))).Get<ShopOptions>("Shop").Greeting);
        Assert.Equal("hers", (await host.Manager.ForAsync(SettingScope.User(brenda))).Get<ShopOptions>("Shop").Greeting);
    }

    [Theory]
    [InlineData("Shop", "Shop:MaxLines", "5", false, true, HttpStatusCode.Forbidden)]      // not opened to users
    [InlineData("Shop", "Shop:Greeting", "x", true, true, HttpStatusCode.Forbidden)]       // a secret
    [InlineData("Mail", "Mail:Host", "x", false, true, HttpStatusCode.Forbidden)]          // a section with nothing opened
    [InlineData("Shop", "Shop:Greeting", "x", false, false, HttpStatusCode.BadRequest)]    // no editor header
    public async Task A_user_is_refused_what_is_not_theirs_to_store(string section, string key, string value, bool secret, bool withHeader, HttpStatusCode expected)
    {
        Guid user = Guid.NewGuid();
        await using EditorHost host = await EditorHost.StartAsync();

        HttpResponseMessage response = await host.Client(EditorHost.Visitor, user).SendAsync(Post($"{Me}/section?name={section}", key, value, secret, withHeader));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(new ShopOptions().MaxLines, (await host.Manager.ForAsync(SettingScope.User(user))).Get<ShopOptions>("Shop").MaxLines);
        Assert.Equal("from the environment", (await host.Manager.ForAsync(SettingScope.User(user))).Get<ShopOptions>("Shop").Greeting);
    }

    [Fact]
    public async Task With_nothing_opened_to_users_there_is_no_users_page()
    {
        await using EditorHost host = await EditorHost.StartAsync(userSettings: false);
        HttpClient client = host.Client(EditorHost.Visitor, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Me)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Post($"{Me}/section?name=Shop", "Shop:Greeting", "x"))).StatusCode);
    }

    [Fact]
    public async Task A_user_is_served_the_script_from_their_own_endpoints_with_no_administrators_policy_at_all()
    {
        await using EditorHost host = await EditorHost.StartAsync(withPolicy: false);
        HttpClient client = host.Client(EditorHost.Visitor, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Me}/assets/settings-editor.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Me)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api)).StatusCode);
    }

    // ---- The default user provider ----------------------------------------------------------

    [Fact]
    public async Task The_default_provider_reads_the_signed_in_user_and_challenges_when_there_is_none()
    {
        Guid brenda = Guid.NewGuid();
        await using EditorHost host = await EditorHost.StartAsync();

        Assert.Equal("The visitor", await host.Client(EditorHost.Visitor, brenda).GetStringAsync("/whoami"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client(role: null).GetAsync("/whoami")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client(EditorHost.Visitor).GetAsync("/whoami")).StatusCode);

        Assert.Equal("visitor@example.org", await host.Client(EditorHost.Visitor, brenda).GetStringAsync($"/who/{brenda}"));
        Assert.Equal("nobody", await host.Client(EditorHost.Visitor, brenda).GetStringAsync($"/who/{Guid.NewGuid()}"));
        Assert.Equal("nobody", await host.Client(role: null).GetStringAsync($"/who/{brenda}"));
    }

    [Fact]
    public void A_user_is_read_from_the_claims_a_sign_in_usually_carries()
    {
        Guid id = Guid.NewGuid();
        ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

        ClaimsUser full = ClaimsUser.From(Principal(new Claim("sub", id.ToString()), new Claim("preferred_username", "brenda@example.org"),
            new Claim("given_name", "Brenda"), new Claim("family_name", "Keeper"), new Claim("name", "Brenda K")))!;
        Assert.Equal(new ClaimsUser(id, "brenda@example.org", "Brenda", "Keeper", "Brenda K"), full);

        ClaimsUser named = ClaimsUser.From(Principal(new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.GivenName, "Brenda"),
            new Claim(ClaimTypes.Surname, "Keeper")))!;
        Assert.Equal("Brenda Keeper", named.DisplayName);
        Assert.Equal(id.ToString("D"), named.Upn);

        Assert.Null(ClaimsUser.From(Principal(new Claim("sub", "auth0|12345"))));
        Assert.Null(ClaimsUser.From(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", id.ToString())]))));
        Assert.Null(ClaimsUser.From(null));
    }

    // ---- Tag helpers ------------------------------------------------------------------------

    private static string Render(TagHelper helper, Action<ViewContext> attach)
    {
        attach(new ViewContext { HttpContext = new DefaultHttpContext() });
        TagHelperOutput output = new("settings", [], (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));
        helper.Process(new TagHelperContext([], new Dictionary<object, object>(), "id"), output);

        using StringWriter writer = new();
        output.WriteTo(writer, System.Text.Encodings.Web.HtmlEncoder.Default);
        return writer.ToString();
    }

    private static IOptions<NucleusSettingsEditorOptions> Editor(string? policy = "Editors") =>
        Options.Create(new NucleusSettingsEditorOptions { AuthorizationPolicy = policy });

    [Fact]
    public void The_editor_tag_offers_a_picker_unless_a_scope_pins_it()
    {
        SettingsEditorTagHelper free = new(Editor(), NullLogger<SettingsEditorTagHelper>.Instance);
        SettingsEditorTagHelper pinned = new(Editor(), NullLogger<SettingsEditorTagHelper>.Instance) { Scope = "Named: Staging" };
        SettingsEditorTagHelper wrong = new(Editor(), NullLogger<SettingsEditorTagHelper>.Instance) { Scope = "user:someone" };

        Assert.Contains("\"mode\":\"admin\",\"scope\":null", Render(free, view => free.ViewContext = view));
        Assert.Contains("\"mode\":\"admin\",\"scope\":\"named:staging\"", Render(pinned, view => pinned.ViewContext = view));
        Assert.Equal(SettingsErrorKind.InvalidConfiguration, Assert.Throws<SettingsException>(() => Render(wrong, view => wrong.ViewContext = view)).Kind);
    }

    [Fact]
    public async Task The_users_tag_renders_for_a_signed_in_user_only_and_talks_to_their_own_endpoints()
    {
        await using EditorHost host = await EditorHost.StartAsync(withPolicy: false);
        UserSettingsTagHelper signedIn = new(Editor(null), host.Manager, new OneUser(new ClaimsUser(Guid.NewGuid(), "b@example.org", null, null, "B"))) { Sections = "Shop" };
        UserSettingsTagHelper anonymous = new(Editor(null), host.Manager, new OneUser(null));

        string html = Render(signedIn, view => signedIn.ViewContext = view);

        Assert.Contains("\"apiBase\":\"/settings/_me\",\"mode\":\"user\",\"scope\":null", html);
        Assert.Contains("\"sections\":[\"Shop\"]", html);
        Assert.Contains("<script src=\"/settings/_me/assets/settings-editor.js?v=", html);
        Assert.Equal("", Render(anonymous, view => anonymous.ViewContext = view));
    }

    [Fact]
    public async Task The_users_tag_renders_nothing_when_nothing_is_opened_to_users()
    {
        await using EditorHost host = await EditorHost.StartAsync(userSettings: false);
        UserSettingsTagHelper helper = new(Editor(), host.Manager, new OneUser(new ClaimsUser(Guid.NewGuid(), "b@example.org", null, null, "B")));

        Assert.Equal("", Render(helper, view => helper.ViewContext = view));
    }

    private sealed class OneUser(IUser? user) : IUserProvider
    {
        public IUser? Get() => user;

        public Task<IUser> GetRequiredAsync(CancellationToken cancellationToken = default) =>
            user is null ? throw new UserRequiredException() : Task.FromResult(user);

        public Task<IUser?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(user?.ID == id ? user : null);
    }

    // ---- Components -------------------------------------------------------------------------

    private static BunitContext Page(EditorHost host, Guid? user = null, bool holdsPolicy = true)
    {
        BunitContext page = new();
        page.Services.AddSingleton(host.Manager);
        page.Services.AddSingleton(host.Services.GetRequiredService<IOptions<NucleusSettingsEditorOptions>>());
        page.Services.AddScoped<SettingsEditorAccess>();
        BunitAuthorizationContext authorization = page.AddAuthorization();
        authorization.SetAuthorized("someone");
        if (holdsPolicy)
            authorization.SetPolicies(EditorHost.Policy);
        if (user is { } id)
            authorization.SetClaims(new Claim("sub", id.ToString()));
        return page;
    }

    [Fact]
    public async Task The_editor_component_edits_the_scope_that_is_picked()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsEditor> editor = page.Render<SettingsEditor>(p => p.Add(e => e.Sections, ["Shop"]));
        Assert.Equal(["database", "application", "named:staging"], editor.FindAll("select option").Take(3).Select(o => o.GetAttribute("value")));

        editor.Find("select").Change("application");
        editor.Find("input[type=text]").Change("for this application");
        await editor.Find("form").SubmitAsync();

        Assert.Equal("for this application", host.Shop.Greeting);
        Assert.Equal("for this application", (await host.Manager.GetSectionAsync("Shop", SettingScope.Application)).Fields[0].Value);
        Assert.False((await host.Manager.GetSectionAsync("Shop")).Fields[0].IsStored);
        Assert.Equal(SettingScope.Application, (await host.Manager.GetSectionAsync("Shop")).Fields[0].OverriddenBy);

        editor.Find("select").Change("database");
        Assert.Contains("The Application scope stores this setting too", editor.Markup);
    }

    [Fact]
    public async Task A_pinned_scope_shows_no_picker()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);

        IRenderedComponent<SettingsEditor> editor = page.Render<SettingsEditor>(p => p
            .Add(e => e.Sections, ["Mail"])
            .Add(e => e.Scope, SettingScope.Named(EditorHost.NamedScope)));
        editor.Find("input[type=text]").Change("smtp.staging.example");
        await editor.Find("form").SubmitAsync();

        Assert.DoesNotContain("Scope</label>", editor.Markup);
        Assert.Equal("smtp.staging.example", host.Mail.Host);
        Assert.Equal(SettingScope.Named(EditorHost.NamedScope), (await host.Manager.GetSectionAsync("Mail", SettingScope.Named(EditorHost.NamedScope))).Fields[0].Scope);
    }

    [Fact]
    public async Task The_users_component_shows_a_user_their_own_settings_and_stores_them_per_user()
    {
        Guid brenda = Guid.NewGuid(), colin = Guid.NewGuid();
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext hers = Page(host, brenda, holdsPolicy: false);
        using BunitContext his = Page(host, colin, holdsPolicy: false);

        IRenderedComponent<UserSettings> page = hers.Render<UserSettings>();
        Assert.Equal(["Greeting text"], page.FindAll("label").Select(l => l.FirstChild!.TextContent.Trim()));
        Assert.DoesNotContain("Add a setting by path", page.Markup);
        Assert.Empty(page.FindAll("button.nav-link"));

        page.Find("input[type=text]").Change("hers");
        await page.Find("form").SubmitAsync();

        Assert.Equal("Saved.", page.Find(".alert-success").TextContent);
        Assert.Equal("hers", (await host.Manager.ForAsync(SettingScope.User(brenda))).Get<ShopOptions>("Shop").Greeting);
        Assert.Equal("from the environment", host.Shop.Greeting);
        Assert.Equal("from the environment", his.Render<UserSettings>().Find("input[type=text]").GetAttribute("value"));
        Assert.Equal("", hers.Render<SettingsEditor>().Markup.Trim());
    }

    [Fact]
    public async Task The_users_component_renders_nothing_for_a_sign_in_that_is_not_a_user()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host, user: null);

        Assert.Equal("", page.Render<UserSettings>().Markup.Trim());
    }
}
