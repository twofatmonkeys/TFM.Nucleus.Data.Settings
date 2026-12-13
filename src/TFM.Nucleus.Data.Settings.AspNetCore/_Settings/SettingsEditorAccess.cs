using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore;

/// <summary>
/// Whether the current user may use the editor components: the same policy the API is behind. No
/// policy, or no way to know who the user is, means no.
/// </summary>
internal sealed class SettingsEditorAccess(
    IOptions<NucleusSettingsEditorOptions> options,
    IAuthorizationService authorization,
    IServiceProvider services)
{
    public async Task<bool> IsAllowedAsync(Task<AuthenticationState>? cascaded)
    {
        string? policy = options.Value.AuthorizationPolicy;
        if (string.IsNullOrWhiteSpace(policy))
            return false;

        Task<AuthenticationState>? state = cascaded ?? services.GetService<AuthenticationStateProvider>()?.GetAuthenticationStateAsync();
        if (state is null)
            return false;

        return (await authorization.AuthorizeAsync((await state).User, policy)).Succeeded;
    }

    /// <summary>
    /// Who is signed in, for a user's own settings: the host's provider's answer, and failing that
    /// the circuit's authentication state read the way the default provider reads a request's,
    /// because an interactive circuit has no request for that provider to look at.
    /// </summary>
    public async Task<IUser?> UserAsync(Task<AuthenticationState>? cascaded)
    {
        if (services.GetService<IUserProvider>()?.Get() is { } user)
            return user;

        Task<AuthenticationState>? state = cascaded ?? services.GetService<AuthenticationStateProvider>()?.GetAuthenticationStateAsync();
        return state is null ? null : ClaimsUser.From((await state).User);
    }
}

/// <summary>Tells the sections below a <see cref="UserSettings"/> whose scope they edit, and that the user was already checked.</summary>
internal sealed record UserSettingsScope(SettingScope Scope);

/// <summary>One setting while it is edited: what a field template renders and binds to.</summary>
public sealed class SettingFieldContext
{
    private readonly Func<string> _read;
    private readonly Action<string> _write;
    private readonly Func<Task> _clear;
    private readonly Func<Task> _copy;

    internal SettingFieldContext(SettingField field, SettingsEditorCssClasses css, string inputId, string scopeName,
        Func<string> read, Action<string> write, Func<Task> clear, Func<Task> copy)
    {
        Field = field;
        Css = css;
        InputId = inputId;
        ScopeName = scopeName;
        _read = read;
        _write = write;
        _clear = clear;
        _copy = copy;
    }

    /// <summary>The name of the scope being edited, as a "Copy to" button names it.</summary>
    public string ScopeName { get; }

    /// <summary>The setting as it stands.</summary>
    public SettingField Field { get; }

    /// <summary>The class names the editor is configured with.</summary>
    public SettingsEditorCssClasses Css { get; }

    /// <summary>An id for the input, unique on the page, for its label.</summary>
    public string InputId { get; }

    /// <summary>
    /// The value being edited, a list's values one per line. Empty means not set; a secret starts
    /// empty and is only replaced when something is typed.
    /// </summary>
    public string Value
    {
        get => _read();
        set => _write(value ?? "");
    }

    /// <summary>Clears the stored row at once, so the other sources apply again.</summary>
    public Task ClearAsync() => _clear();

    /// <summary>
    /// Stores, at once, the value the setting has in another configuration source (an environment
    /// variable, say) in the scope being edited, so it can be removed from there. Offer it only when
    /// <see cref="SettingField.CanCopy"/> is set.
    /// </summary>
    public Task CopyAsync() => _copy();
}
