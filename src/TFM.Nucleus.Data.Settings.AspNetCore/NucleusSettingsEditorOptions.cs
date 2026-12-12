namespace TFM.Nucleus.Data.Settings.AspNetCore;

/// <summary>
/// How the settings editor is exposed. Bound from <see cref="SectionName"/>, which is reserved: the
/// editor cannot be used to change who may use the editor.
/// </summary>
public sealed class NucleusSettingsEditorOptions
{
    public const string SectionName = "TFM:Nucleus:SettingsEditor";

    /// <summary>The header every write to the editor's API must carry, which a cross-site form cannot set.</summary>
    public const string RequestHeader = "X-TFM-Nucleus-Settings";

    /// <summary>
    /// The authorisation policy a user needs. Until it names one the editor does not exist: its API
    /// answers 404 and its tag helpers and components render nothing.
    /// </summary>
    public string? AuthorizationPolicy { get; set; }

    /// <summary>Where the editor's API is mounted. <c>/settings</c> by default.</summary>
    public string RoutePrefix { get; set; } = "/settings";

    /// <summary>The class names the editor renders with. Bootstrap 5 by default.</summary>
    public SettingsEditorCssClasses CssClasses { get; } = new();

    internal string NormalisedRoutePrefix => "/" + (RoutePrefix ?? "").Trim().Trim('/');

    public override string ToString() =>
        $"RoutePrefix='{NormalisedRoutePrefix}', AuthorizationPolicy={(string.IsNullOrWhiteSpace(AuthorizationPolicy) ? "not set (editor off)" : AuthorizationPolicy)}";
}

/// <summary>Every class name the editor emits, so a host without Bootstrap names its own.</summary>
public sealed class SettingsEditorCssClasses
{
    public string Container { get; set; } = "tfm-settings";
    public string Nav { get; set; } = "nav nav-pills mb-3";
    public string NavLink { get; set; } = "nav-link";
    public string NavLinkActive { get; set; } = "active";
    public string Heading { get; set; } = "h5 mb-3";
    public string Field { get; set; } = "mb-3";
    public string Label { get; set; } = "form-label";
    public string Input { get; set; } = "form-control";
    public string Select { get; set; } = "form-select";
    public string Check { get; set; } = "form-check mt-2";
    public string CheckInput { get; set; } = "form-check-input";
    public string CheckLabel { get; set; } = "form-check-label";
    public string Help { get; set; } = "form-text";
    public string Badge { get; set; } = "badge text-bg-secondary ms-2";
    public string BadgeStored { get; set; } = "badge text-bg-primary ms-2";
    public string Button { get; set; } = "btn btn-outline-secondary btn-sm mt-2";
    public string ButtonPrimary { get; set; } = "btn btn-primary";
    public string AlertError { get; set; } = "alert alert-danger";
    public string AlertSuccess { get; set; } = "alert alert-success";
    public string AlertInfo { get; set; } = "alert alert-info";
}
