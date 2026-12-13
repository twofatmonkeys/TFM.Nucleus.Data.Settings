using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Tests;

public sealed class EditorComponentTests
{
    /// <summary>A Blazor page over a real host's settings, with the user the test signs in.</summary>
    private static BunitContext Page(EditorHost host, bool signedIn = true, bool holdsPolicy = true)
    {
        BunitContext page = new();
        page.Services.AddSingleton(host.Manager);
        page.Services.AddSingleton(host.Services.GetRequiredService<IOptions<NucleusSettingsEditorOptions>>());
        page.Services.AddScoped<SettingsEditorAccess>();
        BunitAuthorizationContext authorization = page.AddAuthorization();
        if (signedIn)
        {
            authorization.SetAuthorized("someone");
            if (holdsPolicy)
                authorization.SetPolicies(EditorHost.Policy);
        }

        return page;
    }

    private static IElement Input<T>(IRenderedComponent<T> rendered, string label) where T : IComponent =>
        rendered.FindAll("label").First(l => l.TextContent.Trim().StartsWith(label, StringComparison.Ordinal))
            .ParentElement!.QuerySelector("input,select,textarea")!;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task A_user_without_the_policy_is_shown_nothing(bool signedIn, bool holdsPolicy)
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host, signedIn, holdsPolicy);

        Assert.Equal("", page.Render<SettingsEditor>().Markup.Trim());
        Assert.Equal("", page.Render<SettingsSection>(p => p.Add(s => s.Name, "Shop")).Markup.Trim());
    }

    [Fact]
    public async Task With_no_policy_named_nobody_is_shown_anything()
    {
        await using EditorHost host = await EditorHost.StartAsync(withPolicy: false);
        using BunitContext page = Page(host);

        Assert.Equal("", page.Render<SettingsEditor>().Markup.Trim());
    }

    [Fact]
    public async Task The_editor_shows_every_section_or_the_ones_it_is_given()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);

        IRenderedComponent<SettingsEditor> all = page.Render<SettingsEditor>();
        Assert.Equal(["The shop", "Mail"], all.FindAll("button.nav-link").Select(b => b.TextContent));
        Assert.Contains("Greeting text", all.Markup);

        all.FindAll("button.nav-link")[1].Click();
        Assert.Contains("Mail:Host", all.Markup);
        Assert.DoesNotContain("Shop:Greeting", all.Markup);

        IRenderedComponent<SettingsEditor> one = page.Render<SettingsEditor>(p => p.Add(e => e.Sections, ["Mail"]));
        Assert.Empty(one.FindAll("button.nav-link"));
        Assert.Contains("Mail:Host", one.Markup);
    }

    [Fact]
    public async Task A_change_is_saved_applied_and_reported()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        SettingsSectionView? saved = null;
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p
            .Add(s => s.Name, "Shop")
            .Add(s => s.OnSaved, view => saved = view));
        Assert.Equal("from the environment", Input(section, "Greeting text").GetAttribute("value"));

        Input(section, "Greeting text").Change("from the editor");
        Input(section, "Enabled").Change("true");
        await section.Find("form").SubmitAsync();

        Assert.Equal("from the editor", host.Shop.Greeting);
        Assert.True(host.Shop.Enabled);
        Assert.Equal("Saved.", section.Find(".alert-success").TextContent);
        Assert.NotNull(saved);
        Assert.Equal(2, section.FindAll("button").Count(b => b.TextContent == "Clear stored value"));
    }

    [Fact]
    public async Task A_refused_value_is_shown_and_nothing_is_saved()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Shop"));

        Input(section, "MaxLines").Change("500");
        await section.Find("form").SubmitAsync();

        Assert.Contains("between 1 and 100", section.Find(".alert-danger").TextContent);
        Assert.Equal(10, host.Shop.MaxLines);
    }

    [Fact]
    public async Task A_value_from_another_source_has_a_button_that_copies_it_to_the_scope_being_edited()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Shop"));

        // Only the greeting comes from another source; nothing is stored yet.
        AngleSharp.Dom.IElement copy = Assert.Single(section.FindAll("button"), b => b.TextContent.StartsWith("Copy to ", StringComparison.Ordinal));
        Assert.DoesNotContain(section.FindAll("button"), b => b.TextContent == "Clear stored value");

        await copy.ClickAsync();

        SettingsSectionView view = await host.Manager.GetSectionAsync("Shop");
        SettingField greeting = view.Fields.Single(field => field.Name == "Greeting");
        Assert.True(greeting.IsStored);
        Assert.Equal("from the environment", greeting.Value);
        Assert.Contains("Copied Greeting text", section.Find(".alert-success").TextContent);
        // Stored now, so the button is the one that clears it.
        Assert.DoesNotContain(section.FindAll("button"), b => b.TextContent.StartsWith("Copy to ", StringComparison.Ordinal));
        Assert.Single(section.FindAll("button"), b => b.TextContent == "Clear stored value");
    }

    [Fact]
    public async Task Clearing_a_stored_value_returns_the_other_source()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        await host.Manager.SaveAsync("Shop", [new SettingChange("Shop:Greeting", "stored")]);
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Shop"));

        await section.FindAll("button").Single(b => b.TextContent == "Clear stored value").ClickAsync();

        Assert.Equal("from the environment", host.Shop.Greeting);
        Assert.Equal("from the environment", Input(section, "Greeting text").GetAttribute("value"));
    }

    [Fact]
    public async Task A_secret_is_never_rendered_and_a_restart_is_mentioned_where_one_is_needed()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Mail"));

        Input(section, "ApiKey").Change("s3cret-value");
        await section.Find("form").SubmitAsync();

        Assert.Equal("s3cret-value", host.Mail.ApiKey);
        Assert.DoesNotContain("s3cret-value", section.Markup);
        Assert.Equal("password", Input(section, "ApiKey").GetAttribute("type"));
        Assert.Contains("restarts", section.Find(".alert-success").TextContent);
    }

    [Fact]
    public async Task A_setting_can_be_added_by_path_unless_the_page_turns_that_off()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);
        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Mail"));

        Input(section, "Add a setting by path").Change("Extra:Flag");
        section.Find("input[aria-label=Value]").Change("on");
        await section.Find("form").SubmitAsync();

        Assert.Contains((await host.Manager.GetSectionAsync("Mail")).Fields, f => f is { Key: "Mail:Extra:Flag", Kind: SettingFieldKind.Raw, Value: "on" });
        IRenderedComponent<SettingsSection> closed = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Mail").Add(s => s.AllowNewPaths, false));
        Assert.DoesNotContain("Add a setting by path", closed.Markup);
    }

    [Fact]
    public async Task A_host_renders_a_field_its_own_way()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);

        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p
            .Add(s => s.Name, "Shop")
            .Add(s => s.FieldTemplate, setting => $"<p class=\"mine\">{setting.Field.Key}</p>"));

        Assert.Equal(["Shop:Greeting", "Shop:MaxLines", "Shop:Enabled", "Shop:Origins"], section.FindAll("p.mine").Select(p => p.TextContent));
        Assert.DoesNotContain(section.FindAll("label"), l => l.TextContent.Contains("Greeting"));
    }

    [Fact]
    public async Task An_unknown_section_says_so()
    {
        await using EditorHost host = await EditorHost.StartAsync();
        using BunitContext page = Page(host);

        IRenderedComponent<SettingsSection> section = page.Render<SettingsSection>(p => p.Add(s => s.Name, "Elsewhere"));

        Assert.Contains("Elsewhere", section.Find(".alert-danger").TextContent);
    }
}
