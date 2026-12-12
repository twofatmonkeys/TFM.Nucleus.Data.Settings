using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TFM.Nucleus.Data.Settings.AspNetCore.Editor;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Tests;

public sealed class EditorApiTests
{
    private const string Api = "/settings/_manage";

    private static HttpRequestMessage Post(string url, object body, bool withHeader = true)
    {
        HttpRequestMessage request = new(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (withHeader)
            request.Headers.Add(NucleusSettingsEditorOptions.RequestHeader, "1");
        return request;
    }

    private static object Change(string key, string? value) => new { changes = new[] { new { key, value } } };

    private static JsonElement Field(JsonElement view, string name) =>
        view.GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("name").GetString() == name);

    // ---- The gate ---------------------------------------------------------------------------

    [Fact]
    public async Task With_no_policy_the_editor_does_not_exist()
    {
        await using EditorHost host = await EditorHost.StartAsync(withPolicy: false);
        HttpClient client = host.Client();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Api}/assets/settings-editor.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Post($"{Api}/section?name=Shop", Change("Shop:Greeting", "x")))).StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(EditorHost.Visitor, HttpStatusCode.Forbidden)]
    public async Task A_caller_without_the_policy_reaches_nothing(string? role, HttpStatusCode expected)
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client(role);

        Assert.Equal(expected, (await client.GetAsync(Api)).StatusCode);
        Assert.Equal(expected, (await client.GetAsync($"{Api}/section?name=Shop")).StatusCode);
        Assert.Equal(expected, (await client.GetAsync($"{Api}/assets/settings-editor.js")).StatusCode);
        Assert.Equal(expected, (await client.SendAsync(Post($"{Api}/section?name=Shop", Change("Shop:Greeting", "x")))).StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
    }

    [Fact]
    public async Task A_write_without_the_editors_header_is_refused()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        HttpResponseMessage response = await host.Client().SendAsync(Post($"{Api}/section?name=Shop", Change("Shop:Greeting", "x"), withHeader: false));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
    }

    // ---- Reading ----------------------------------------------------------------------------

    [Fact]
    public async Task The_sections_are_listed_and_a_page_can_ask_for_some_in_its_own_order()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client();

        JsonElement all = await client.GetFromJsonAsync<JsonElement>(Api);
        JsonElement some = await client.GetFromJsonAsync<JsonElement>($"{Api}?sections=mail,Nothing,Shop");

        Assert.Equal(["Shop", "Mail"], all.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("The shop", all.GetProperty("sections")[0].GetProperty("title").GetString());
        Assert.Equal(["Mail", "Shop"], some.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.True(some.GetProperty("sections")[0].GetProperty("requiresRestart").GetBoolean());
    }

    [Fact]
    public async Task A_section_reports_each_setting_with_its_value_and_source()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        JsonElement view = await host.Client().GetFromJsonAsync<JsonElement>($"{Api}/section?name=shop");

        JsonElement greeting = Field(view, "Greeting");
        Assert.Equal("Shop:Greeting", greeting.GetProperty("key").GetString());
        Assert.Equal("Greeting text", greeting.GetProperty("label").GetString());
        Assert.Equal("from the environment", greeting.GetProperty("value").GetString());
        Assert.Equal("hello", greeting.GetProperty("defaultValue").GetString());
        Assert.Equal("Configuration", greeting.GetProperty("source").GetString());
        Assert.Equal("Text", greeting.GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client().GetAsync($"{Api}/section?name=Elsewhere")).StatusCode);
    }

    // ---- Writing ----------------------------------------------------------------------------

    [Fact]
    public async Task A_save_is_stored_applied_and_returned()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        HttpResponseMessage response = await host.Client().SendAsync(Post($"{Api}/section?name=Shop", new
        {
            changes = new object[]
            {
                new { key = "Shop:Greeting", value = "from the editor" },
                new { key = "Shop:Origins", value = "https://a.example\nhttps://b.example" },
            },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement greeting = Field(await response.Content.ReadFromJsonAsync<JsonElement>(), "Greeting");
        Assert.Equal("Database", greeting.GetProperty("source").GetString());
        Assert.True(greeting.GetProperty("isStored").GetBoolean());
        Assert.Equal("from the editor", host.Shop.Greeting);
        Assert.Equal(["https://a.example", "https://b.example"], host.Shop.Origins);

        response = await host.Client().SendAsync(Post($"{Api}/section?name=Shop", Change("Shop:Greeting", null)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("from the environment", host.Shop.Greeting);
    }

    [Fact]
    public async Task A_refused_value_is_a_400_that_says_why_and_changes_nothing()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        HttpResponseMessage response = await host.Client().SendAsync(Post($"{Api}/section?name=Shop", Change("Shop:MaxLines", "500")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonElement error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("between 1 and 100", Assert.Single(error.GetProperty("errors").EnumerateArray()).GetString());
        Assert.Equal(10, host.Shop.MaxLines);
    }

    [Theory]
    [InlineData("Shop", """{"changes":[]}""", HttpStatusCode.BadRequest)]
    [InlineData("Shop", """{"changes":[{"value":"x"}]}""", HttpStatusCode.BadRequest)]
    [InlineData("Shop", "not json", HttpStatusCode.BadRequest)]
    [InlineData("Shop", """{"changes":[{"key":"Mail:Host","value":"x"}]}""", HttpStatusCode.BadRequest)]
    [InlineData("Elsewhere", """{"changes":[{"key":"Elsewhere:A","value":"x"}]}""", HttpStatusCode.NotFound)]
    public async Task A_request_that_makes_no_sense_is_refused(string section, string body, HttpStatusCode expected)
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpRequestMessage request = new(HttpMethod.Post, $"{Api}/section?name={section}")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(NucleusSettingsEditorOptions.RequestHeader, "1");

        Assert.Equal(expected, (await host.Client().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_secret_reaches_the_application_and_no_response_ever_carries_it()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        HttpClient client = host.Client();

        HttpResponseMessage saved = await client.SendAsync(Post($"{Api}/section?name=Mail", Change("Mail:ApiKey", "s3cret-value")));
        string afterSave = await saved.Content.ReadAsStringAsync();
        string afterRead = await client.GetStringAsync($"{Api}/section?name=Mail");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("s3cret-value", host.Mail.ApiKey);
        Assert.DoesNotContain("s3cret-value", afterSave);
        Assert.DoesNotContain("s3cret-value", afterRead);
        JsonElement key = Field(JsonDocument.Parse(afterRead).RootElement, "ApiKey");
        Assert.True(key.GetProperty("hasValue").GetBoolean());
        Assert.Equal(JsonValueKind.Null, key.GetProperty("value").ValueKind);
    }

    [Fact]
    public async Task With_a_hosts_protector_a_secret_round_trips_and_the_editor_never_sees_it()
    {
        await using EditorHost host = await EditorHost.StartAsync(protector: new ReversingProtector());
        HttpClient client = host.Client();
        string storedValue = ReversingProtector.Reverse("s3cret-value");

        HttpResponseMessage saved = await client.SendAsync(Post($"{Api}/section?name=Mail", Change("Mail:ApiKey", "s3cret-value")));
        string afterSave = await saved.Content.ReadAsStringAsync();
        string afterRead = await client.GetStringAsync($"{Api}/section?name=Mail");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        // Stored in the host's form, read back in the clear by the application.
        Setting row = Assert.Single(await host.Services.GetRequiredService<IObjectDataManager>().LoadAsync<Setting>(setting => setting.IsSecret));
        Assert.Equal($"{ReversingProtector.Prefix}{row.UniqueKey}:{storedValue}", row.Value);
        Assert.Equal("s3cret-value", host.Mail.ApiKey);

        // The editor is told that it is set, and gets neither the value nor its stored form.
        foreach (string body in new[] { afterSave, afterRead })
        {
            Assert.DoesNotContain("s3cret-value", body);
            Assert.DoesNotContain(storedValue, body);
            Assert.DoesNotContain(ReversingProtector.Prefix, body);
        }

        JsonElement key = Field(JsonDocument.Parse(afterRead).RootElement, "ApiKey");
        Assert.True(key.GetProperty("hasValue").GetBoolean());
        Assert.Equal(JsonValueKind.Null, key.GetProperty("value").ValueKind);
    }

    [Fact]
    public async Task The_editors_own_options_are_reserved_so_it_cannot_change_who_may_use_it()
    {
        await using EditorHost host = await EditorHost.StartAsync();

        NucleusSettingsOptions options = host.Services.GetRequiredService<IOptions<NucleusSettingsOptions>>().Value;

        Assert.Contains(NucleusSettingsEditorOptions.SectionName, options.ReservedSections);
    }

    // ---- Delivery ---------------------------------------------------------------------------

    [Fact]
    public async Task The_script_is_served_from_behind_the_policy_and_the_prefix_is_the_hosts()
    {
        await using EditorHost host = await EditorHost.StartAsync(editor => editor.RoutePrefix = "admin/app-settings/");
        HttpClient client = host.Client();

        HttpResponseMessage script = await client.GetAsync("/admin/app-settings/_manage/assets/settings-editor.js");

        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
        Assert.Contains("data-tfm-settings", await script.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api)).StatusCode);
    }

    [Fact]
    public void The_script_never_assigns_markup()
    {
        using Stream stream = typeof(SettingsEditorController).Assembly.GetManifestResourceStream(EditorApi.ScriptName)!;
        string script = new StreamReader(stream).ReadToEnd();

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
        Assert.DoesNotContain("document.write", script);
    }

    // ---- Tag helpers ------------------------------------------------------------------------

    private static string Render(SettingsEditorTagHelperBase helper, string pathBase = "")
    {
        DefaultHttpContext http = new();
        http.Request.PathBase = pathBase;
        helper.ViewContext = new ViewContext { HttpContext = http };
        TagHelperOutput output = new("settings-editor", [], (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));
        helper.Process(new TagHelperContext([], new Dictionary<object, object>(), "id"), output);

        using StringWriter writer = new();
        output.WriteTo(writer, System.Text.Encodings.Web.HtmlEncoder.Default);
        return writer.ToString();
    }

    private static IOptions<NucleusSettingsEditorOptions> Editor(string? policy) =>
        Options.Create(new NucleusSettingsEditorOptions { AuthorizationPolicy = policy, RoutePrefix = "/admin/settings" });

    [Fact]
    public void The_editor_tag_renders_its_container_configuration_and_script()
    {
        SettingsEditorTagHelper helper = new(Editor("Editors"), NullLogger<SettingsEditorTagHelper>.Instance) { Sections = "Shop, Mail" };

        string html = Render(helper, "/site");

        Assert.StartsWith("<div class=\"tfm-settings\" data-tfm-settings=\"\">", html);
        Assert.Contains("\"apiBase\":\"/site/admin/settings/_manage\"", html);
        Assert.Contains("\"sections\":[\"Shop\",\"Mail\"]", html);
        Assert.Contains($"\"header\":\"{NucleusSettingsEditorOptions.RequestHeader}\"", html);
        Assert.Contains("<script src=\"/site/admin/settings/_manage/assets/settings-editor.js?v=", html);
    }

    [Fact]
    public void The_section_tag_names_one_section()
    {
        SettingsSectionTagHelper helper = new(Editor("Editors"), NullLogger<SettingsSectionTagHelper>.Instance) { Name = "Shop" };

        Assert.Contains("\"sections\":[\"Shop\"]", Render(helper));
    }

    [Fact]
    public void A_class_name_cannot_close_the_configuration_script()
    {
        IOptions<NucleusSettingsEditorOptions> options = Editor("Editors");
        options.Value.CssClasses.Input = "</script><script>alert(1)</script>";
        SettingsEditorTagHelper helper = new(options, NullLogger<SettingsEditorTagHelper>.Instance);

        Assert.DoesNotContain("<script>alert", Render(helper));
    }

    [Fact]
    public void With_no_policy_the_tags_render_nothing()
    {
        SettingsEditorTagHelper helper = new(Editor(null), NullLogger<SettingsEditorTagHelper>.Instance);

        Assert.Equal("", Render(helper));
    }
}
