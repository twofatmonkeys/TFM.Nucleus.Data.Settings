using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore;

/// <summary>
/// A user's own settings page. It renders nothing when nobody is signed in. The administrators'
/// policy plays no part: a user edits their own values and nobody else's.
/// </summary>
public partial class UserSettings : ComponentBase
{
    private IReadOnlyList<SettingsSectionInfo> _sections = [];
    private UserSettingsScope? _scope;
    private string _current = "";

    /// <summary>The sections to show, in order. Every section with a setting opened to users when null or empty.</summary>
    [Parameter]
    public IReadOnlyList<string>? Sections { get; set; }

    /// <summary>Renders each setting the host's own way. The editor's own field when not given.</summary>
    [Parameter]
    public RenderFragment<SettingFieldContext>? FieldTemplate { get; set; }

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

    protected override async Task OnParametersSetAsync()
    {
        IUser? user = await Access.UserAsync(AuthenticationState);
        if (user is null)
        {
            _scope = null;
            return;
        }

        // Fixed for the component's life: the cascading value below is, and the user of a circuit does not change.
        _scope ??= new UserSettingsScope(SettingScope.User(user));
        IReadOnlyList<SettingsSectionInfo> open = [.. Manager.Sections.Where(section => section.HasUserSettings)];
        _sections = Sections is { Count: > 0 }
            ? [.. Sections.Select(name => open.FirstOrDefault(section => section.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).OfType<SettingsSectionInfo>()]
            : open;
        if (!_sections.Any(section => section.Name == _current))
            _current = _sections.Count > 0 ? _sections[0].Name : "";
    }
}
