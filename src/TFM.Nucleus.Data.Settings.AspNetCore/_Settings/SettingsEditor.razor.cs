using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore;

public partial class SettingsEditor : ComponentBase
{
    private IReadOnlyList<SettingsSectionInfo> _sections = [];
    private readonly string _scopeId = $"tfm-setting-{Guid.NewGuid():N}";
    private SettingScope _picked;
    private string _current = "";
    private bool _allowed;

    /// <summary>The sections to show, in order. Every registered section when null or empty.</summary>
    [Parameter]
    public IReadOnlyList<string>? Sections { get; set; }

    /// <summary>
    /// Pins the editor to one scope. With none it offers a picker over the scopes the application
    /// reads: the database, the application, and each named scope it lists.
    /// </summary>
    [Parameter]
    public SettingScope? Scope { get; set; }

    /// <summary>Renders each setting the host's own way. The editor's own field when not given.</summary>
    [Parameter]
    public RenderFragment<SettingFieldContext>? FieldTemplate { get; set; }

    /// <summary>Whether a setting that is no property of a section's class can be added by its path. On by default.</summary>
    [Parameter]
    public bool AllowNewPaths { get; set; } = true;

    /// <summary>Raised after a save or a clear has been stored.</summary>
    [Parameter]
    public EventCallback<SettingsSectionView> OnSaved { get; set; }

    [CascadingParameter]
    private Task<AuthenticationState>? AuthenticationState { get; set; }

    [Inject]
    private ISettingsManager Manager { get; set; } = null!;

    [Inject]
    private IOptions<NucleusSettingsEditorOptions> Options { get; set; } = null!;

    [Inject]
    private SettingsEditorAccess Access { get; set; } = null!;

    private SettingsEditorCssClasses Css => Options.Value.CssClasses;

    private SettingScope EditedScope => Scope ?? _picked;

    private string PickedScope
    {
        get => _picked.ToString();
        set => _picked = SettingScope.TryParse(value, out SettingScope scope) ? scope : default;
    }

    protected override async Task OnParametersSetAsync()
    {
        _allowed = await Access.IsAllowedAsync(AuthenticationState);
        if (!_allowed)
            return;

        IReadOnlyList<SettingsSectionInfo> all = Manager.Sections;
        _sections = Sections is { Count: > 0 }
            ? [.. Sections.Select(name => all.FirstOrDefault(section => section.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).OfType<SettingsSectionInfo>()]
            : all;
        if (!_sections.Any(section => section.Name == _current))
            _current = _sections.Count > 0 ? _sections[0].Name : "";
    }
}
