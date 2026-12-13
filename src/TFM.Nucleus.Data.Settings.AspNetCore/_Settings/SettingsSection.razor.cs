using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore;

public partial class SettingsSection : ComponentBase
{
    private static readonly string[] BooleanChoices = ["true", "false"];

    private readonly string _newPathId = $"tfm-setting-{Guid.NewGuid():N}";
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _initial = new(StringComparer.OrdinalIgnoreCase);
    private List<SettingFieldContext> _fields = [];
    private IReadOnlyList<string> _errors = [];
    private SettingsSectionView? _view;
    private (string Name, SettingScope Scope)? _loaded;
    private string? _message;
    private string _newPath = "";
    private string _newValue = "";
    private bool _newSecret;
    private bool _allowed;
    private bool _busy;

    /// <summary>The section to edit: the name it was registered under.</summary>
    [Parameter, EditorRequired]
    public string Name { get; set; } = "";

    /// <summary>
    /// The scope to edit: the database's by default, or the application's or a named one. Inside a
    /// <see cref="UserSettings"/> it is always the signed-in user's.
    /// </summary>
    [Parameter]
    public SettingScope Scope { get; set; }

    /// <summary>Renders each setting the host's own way. The editor's own field when not given.</summary>
    [Parameter]
    public RenderFragment<SettingFieldContext>? FieldTemplate { get; set; }

    /// <summary>Whether a setting that is no property of the section's class can be added by its path. On by default.</summary>
    [Parameter]
    public bool AllowNewPaths { get; set; } = true;

    /// <summary>Raised after a save or a clear has been stored.</summary>
    [Parameter]
    public EventCallback<SettingsSectionView> OnSaved { get; set; }

    [CascadingParameter]
    private Task<AuthenticationState>? AuthenticationState { get; set; }

    [CascadingParameter]
    private UserSettingsScope? UserScope { get; set; }

    [Inject]
    private ISettingsManager Manager { get; set; } = null!;

    [Inject]
    private IOptions<NucleusSettingsEditorOptions> Options { get; set; } = null!;

    [Inject]
    private SettingsEditorAccess Access { get; set; } = null!;

    private SettingsEditorCssClasses Css => Options.Value.CssClasses;

    private SettingScope EditedScope => UserScope?.Scope ?? Scope;

    // A user's own page stores only what the host opened to users, so it offers no path of the user's choosing.
    private bool CanAddPaths => AllowNewPaths && UserScope is null;

    // The UserSettings above already established who the user is; anywhere else it is the administrators' policy.
    private async Task<bool> IsAllowedAsync() => UserScope is not null || await Access.IsAllowedAsync(AuthenticationState);

    /// <summary>The values a select offers: a choice's own, or true and false.</summary>
    internal static IReadOnlyList<string> ChoicesOf(SettingField field) =>
        field.Kind == SettingFieldKind.Boolean ? BooleanChoices : field.Choices;

    protected override async Task OnParametersSetAsync()
    {
        _allowed = await IsAllowedAsync();
        (string Name, SettingScope Scope) wanted = (Name.ToLowerInvariant(), EditedScope);
        if (!_allowed || _loaded == wanted)
            return;

        _message = null;
        _errors = [];
        try
        {
            Show(await Manager.GetSectionAsync(Name, EditedScope));
        }
        catch (SettingsException ex)
        {
            _view = null;
            _errors = [ex.Message];
        }

        _loaded = wanted;
    }

    private void Show(SettingsSectionView view)
    {
        _view = view;
        _values.Clear();
        _initial.Clear();
        _fields = new List<SettingFieldContext>(view.Fields.Count);
        foreach (SettingField field in view.Fields)
        {
            string value = field.Value ?? "";
            if (field.Kind is SettingFieldKind.Boolean or SettingFieldKind.Choice)
                value = ChoicesOf(field).FirstOrDefault(choice => choice.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? "";

            string key = field.Key;
            _values[key] = _initial[key] = value;
            _fields.Add(new SettingFieldContext(field, Css, $"tfm-setting-{Guid.NewGuid():N}", view.Scope.DisplayName,
                () => _values[key], edited => _values[key] = edited,
                () => StoreAsync([new SettingChange(key, null)], $"Cleared {field.Label}."),
                () => StoreAsync([SettingChange.Copy(key)], $"Copied {field.Label} from {field.SourceName} to the {view.Scope.DisplayName} scope. It can now be removed from {field.SourceName}.")));
        }
    }

    private Task SaveAsync()
    {
        if (_view is null)
            return Task.CompletedTask;

        List<SettingChange> changes = [];
        foreach (SettingFieldContext context in _fields)
        {
            string key = context.Field.Key;
            string value = _values[key];
            if (value == _initial[key])
                continue;

            // An emptied setting goes back to the other sources; one that was never stored has nothing to clear.
            if (value.Length > 0)
                changes.Add(new SettingChange(key, value));
            else if (context.Field.IsStored)
                changes.Add(new SettingChange(key, null));
        }

        string path = _newPath.Trim().Trim(':');
        if (CanAddPaths && path.Length > 0)
            changes.Add(new SettingChange($"{_view.Name}:{path}", _newValue, _newSecret));

        if (changes.Count == 0)
        {
            _errors = [];
            _message = "Nothing has changed.";
            return Task.CompletedTask;
        }

        return StoreAsync(changes, "Saved.");
    }

    private async Task StoreAsync(IReadOnlyCollection<SettingChange> changes, string message)
    {
        if (_view is null || _busy)
            return;

        _busy = true;
        try
        {
            // The circuit outlives the check made when the page was rendered.
            if (!await IsAllowedAsync())
            {
                _allowed = false;
                return;
            }

            await Manager.SaveAsync(_view.Name, changes, EditedScope);
            Show(await Manager.GetSectionAsync(_view.Name, EditedScope));
            _newPath = _newValue = "";
            _newSecret = false;
            _errors = [];
            _message = _view.RequiresRestart && UserScope is null ? $"{message} It applies when the application next restarts." : message;
            await OnSaved.InvokeAsync(_view);
        }
        catch (SettingsException ex)
        {
            _message = null;
            _errors = ex.Errors.Count > 0 ? ex.Errors : [ex.Message];
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }
}
