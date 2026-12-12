using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Editor;

/// <summary>
/// <c>&lt;settings-editor /&gt;</c>: the administrators' editor on the host's own page, for every
/// registered section or for the ones <c>sections</c> names, with a scope picker unless
/// <c>scope</c> pins it to one.
/// </summary>
[HtmlTargetElement("settings-editor", TagStructure = TagStructure.WithoutEndTag)]
public sealed class SettingsEditorTagHelper(IOptions<NucleusSettingsEditorOptions> options, ILogger<SettingsEditorTagHelper> logger)
    : SettingsEditorTagHelperBase(options, logger)
{
    /// <summary>The sections to show, comma separated and in order. Every registered section when empty.</summary>
    [HtmlAttributeName("sections")]
    public string? Sections { get; set; }

    protected override IReadOnlyList<string>? ShownSections =>
        (Sections ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}

/// <summary><c>&lt;settings-section name="..." /&gt;</c>: one section's form, to place in a page of the host's own design.</summary>
[HtmlTargetElement("settings-section", Attributes = "name", TagStructure = TagStructure.WithoutEndTag)]
public sealed class SettingsSectionTagHelper(IOptions<NucleusSettingsEditorOptions> options, ILogger<SettingsSectionTagHelper> logger)
    : SettingsEditorTagHelperBase(options, logger)
{
    /// <summary>The section to show.</summary>
    [HtmlAttributeName("name")]
    public string Name { get; set; } = "";

    protected override IReadOnlyList<string>? ShownSections => string.IsNullOrWhiteSpace(Name) ? null : [Name.Trim()];
}

/// <summary>
/// <c>&lt;user-settings /&gt;</c>: the signed-in user's own values for the settings the host opened
/// to users. It renders nothing when nobody is signed in or nothing is opened. The administrators'
/// policy plays no part.
/// </summary>
[HtmlTargetElement("user-settings", TagStructure = TagStructure.WithoutEndTag)]
public sealed class UserSettingsTagHelper(IOptions<NucleusSettingsEditorOptions> options, ISettingsManager manager, IUserProvider users) : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    /// <summary>The sections to show, comma separated and in order. Every section with a setting opened to users when empty.</summary>
    [HtmlAttributeName("sections")]
    public string? Sections { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (users.Get() is null || !manager.Sections.Any(section => section.HasUserSettings))
        {
            output.SuppressOutput();
            return;
        }

        string[] sections = (Sections ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        SettingsEditorMarkup.Write(output, ViewContext, options.Value, SettingsEditorRouteConvention.UserSegment, "user", sections, null);
    }
}

public abstract class SettingsEditorTagHelperBase(IOptions<NucleusSettingsEditorOptions> options, ILogger logger) : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    /// <summary>
    /// Pins the element to one scope: <c>database</c>, <c>application</c> or <c>named:&lt;name&gt;</c>.
    /// With none the editor offers a picker over the scopes the application reads.
    /// </summary>
    [HtmlAttributeName("scope")]
    public string? Scope { get; set; }

    /// <summary>The sections the element shows; empty for all of them, null to render nothing.</summary>
    protected abstract IReadOnlyList<string>? ShownSections { get; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        NucleusSettingsEditorOptions editor = options.Value;
        IReadOnlyList<string>? sections = ShownSections;
        if (string.IsNullOrWhiteSpace(editor.AuthorizationPolicy) || sections is null)
        {
            if (sections is not null)
                logger.LogWarning("The settings editor rendered nothing: {Section}:{Option} names no policy.",
                    NucleusSettingsEditorOptions.SectionName, nameof(NucleusSettingsEditorOptions.AuthorizationPolicy));
            output.SuppressOutput();
            return;
        }

        string? pinned = null;
        if (!string.IsNullOrWhiteSpace(Scope))
        {
            if (!SettingScope.TryParse(Scope, out SettingScope scope))
                throw new SettingsException(SettingsErrorKind.InvalidConfiguration, $"scope=\"{Scope}\" is not a scope. Use database, application or named:<name>.");
            pinned = scope.ToString();
        }

        SettingsEditorMarkup.Write(output, ViewContext, editor, SettingsEditorRouteConvention.ManageSegment, "admin", sections, pinned);
    }
}

/// <summary>The element every tag helper renders: a container, its configuration and the script that starts it.</summary>
internal static class SettingsEditorMarkup
{
    public static void Write(TagHelperOutput output, ViewContext view, NucleusSettingsEditorOptions editor, string segment, string mode,
        IReadOnlyList<string> sections, string? scope)
    {
        string apiBase = $"{view.HttpContext.Request.PathBase}{editor.NormalisedRoutePrefix.TrimEnd('/')}/{segment}";
        string config = JsonSerializer.Serialize(new
        {
            apiBase,
            mode,
            scope,
            header = NucleusSettingsEditorOptions.RequestHeader,
            sections,
            css = editor.CssClasses,
        }, EditorApi.Json);

        // System.Text.Json escapes <, > and & by default, so the configuration cannot close its own script element.
        output.TagName = "div";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", editor.CssClasses.Container);
        output.Attributes.SetAttribute("data-tfm-settings", "");
        output.Content.SetHtmlContent($"<script type=\"application/json\">{config}</script>");
        output.PostElement.SetHtmlContent(
            $"<script src=\"{System.Net.WebUtility.HtmlEncode(apiBase)}/assets/{EditorApi.ScriptName}?v={Uri.EscapeDataString(EditorApi.ScriptVersion)}\"></script>");
    }
}
