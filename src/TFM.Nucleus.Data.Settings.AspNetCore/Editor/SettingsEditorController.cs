using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings.AspNetCore.Editor;

/// <summary>
/// The API the administrators' editor talks to, mounted at <c>{RoutePrefix}/_manage</c>. It edits
/// the database, application and named scopes. It reads the loaded snapshot; only a save, and the
/// first read of a named scope the application does not list, reach the database.
/// </summary>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[TypeFilter(typeof(SettingsEditorAuthorizationFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SettingsEditorController(ISettingsManager manager) : ControllerBase
{
    /// <summary>The registered sections, or those of them a page asked for in the order it asked, and the scopes to offer.</summary>
    [HttpGet("")]
    public IActionResult Sections([FromQuery] string? sections = null) => EditorApi.Result(StatusCodes.Status200OK,
        new EditorApi.SectionList(EditorApi.Pick(manager.Sections, sections),
            [.. manager.Scopes.Select(scope => new EditorApi.ScopeChoice(scope.ToString(), scope.DisplayName))]));

    [HttpGet("section")]
    public async Task<IActionResult> Section([FromQuery] string name, [FromQuery] string? scope, CancellationToken cancellationToken)
    {
        if (!TryScope(scope, out SettingScope parsed, out IActionResult? refused))
            return refused;
        return await EditorApi.ReadAsync(manager, name, parsed, cancellationToken);
    }

    [HttpPost("section")]
    [RequestSizeLimit(EditorApi.MaxRequestBytes)]
    public async Task<IActionResult> Save([FromQuery] string name, [FromQuery] string? scope, CancellationToken cancellationToken)
    {
        if (!TryScope(scope, out SettingScope parsed, out IActionResult? refused))
            return refused;
        return await EditorApi.SaveAsync(manager, Request, name, parsed, cancellationToken);
    }

    [HttpGet("assets/" + EditorApi.ScriptName)]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Client)]
    public IActionResult Asset() => EditorApi.Script();

    // A user's scope is never named by a request here: SettingScope.TryParse does not read one.
    private static bool TryScope(string? text, out SettingScope scope, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out IActionResult? refused)
    {
        refused = SettingScope.TryParse(text, out scope)
            ? null
            : EditorApi.Result(StatusCodes.Status400BadRequest, new EditorApi.EditorError($"'{text}' is not a scope. Use database, application or named:<name>.", []));
        return refused is null;
    }
}

/// <summary>
/// The API a signed-in user's own settings page talks to, mounted at <c>{RoutePrefix}/_me</c>. The
/// scope is always the caller's own: no request names a user. It offers only the settings the host
/// opened to users, and exists only when there are some.
/// </summary>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[TypeFilter(typeof(UserSettingsFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class UserSettingsController(ISettingsManager manager) : ControllerBase
{
    private SettingScope Mine => SettingScope.User((IUser)HttpContext.Items[typeof(IUser)]!);

    [HttpGet("")]
    public IActionResult Sections([FromQuery] string? sections = null) => EditorApi.Result(StatusCodes.Status200OK,
        new EditorApi.SectionList([.. EditorApi.Pick(manager.Sections, sections).Where(section => section.HasUserSettings)], []));

    [HttpGet("section")]
    public Task<IActionResult> Section([FromQuery] string name, CancellationToken cancellationToken) =>
        EditorApi.ReadAsync(manager, name, Mine, cancellationToken);

    [HttpPost("section")]
    [RequestSizeLimit(EditorApi.MaxRequestBytes)]
    public Task<IActionResult> Save([FromQuery] string name, CancellationToken cancellationToken) =>
        EditorApi.SaveAsync(manager, Request, name, Mine, cancellationToken);

    [HttpGet("assets/" + EditorApi.ScriptName)]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Client)]
    public IActionResult Asset() => EditorApi.Script();
}

/// <summary>What the two controllers share: the wire format, the script and the mapping of failures to statuses.</summary>
internal static class EditorApi
{
    public const string ScriptName = "settings-editor.js";
    public const int MaxRequestBytes = 1_048_576;

    // The editor's own wire format, whatever JSON conventions the host has given its controllers.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly Lazy<byte[]> ScriptBytes = new(() =>
    {
        using Stream stream = typeof(EditorApi).Assembly.GetManifestResourceStream(ScriptName)
            ?? throw new SettingsException(SettingsErrorKind.InvalidConfiguration, $"The embedded resource '{ScriptName}' is missing from the assembly.");
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    });

    /// <summary>A version for the script's URL, so a new package is not served from an old cache.</summary>
    public static string ScriptVersion { get; } =
        typeof(EditorApi).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public static FileContentResult Script() => new(ScriptBytes.Value, "text/javascript; charset=utf-8");

    /// <summary>The sections a page asked for, in the order it asked; all of them when it named none.</summary>
    public static IReadOnlyList<SettingsSectionInfo> Pick(IReadOnlyList<SettingsSectionInfo> all, string? wanted)
    {
        string[] names = (wanted ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Length == 0
            ? all
            : [.. names.Select(name => all.FirstOrDefault(section => section.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).OfType<SettingsSectionInfo>()];
    }

    public static async Task<IActionResult> ReadAsync(ISettingsManager manager, string name, SettingScope scope, CancellationToken cancellationToken)
    {
        try
        {
            return Result(StatusCodes.Status200OK, await manager.GetSectionAsync(name, scope, cancellationToken));
        }
        catch (SettingsException ex)
        {
            return Failure(ex);
        }
    }

    public static async Task<IActionResult> SaveAsync(ISettingsManager manager, HttpRequest request, string name, SettingScope scope, CancellationToken cancellationToken)
    {
        SaveRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<SaveRequest>(request.Body, Json, cancellationToken);
        }
        catch (JsonException)
        {
            return Result(StatusCodes.Status400BadRequest, new EditorError("The request is not valid JSON.", []));
        }

        if (body?.Changes is not { Count: > 0 } changes || changes.Any(change => change is null || string.IsNullOrWhiteSpace(change.Key)))
            return Result(StatusCodes.Status400BadRequest, new EditorError("Send at least one change, each with a key.", []));

        try
        {
            await manager.SaveAsync(name, changes, scope, cancellationToken);
            return Result(StatusCodes.Status200OK, await manager.GetSectionAsync(name, scope, cancellationToken));
        }
        catch (SettingsException ex)
        {
            return Failure(ex);
        }
    }

    public static ContentResult Result(int status, object body) => new()
    {
        StatusCode = status,
        ContentType = "application/json; charset=utf-8",
        Content = JsonSerializer.Serialize(body, body.GetType(), Json),
    };

    private static ContentResult Failure(SettingsException ex) => Result(ex.Kind switch
    {
        SettingsErrorKind.UnknownSection => StatusCodes.Status404NotFound,
        SettingsErrorKind.NotUserEditable => StatusCodes.Status403Forbidden,
        SettingsErrorKind.Unavailable or SettingsErrorKind.DecryptFailed => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    }, new EditorError(ex.Message, ex.Errors));

    /// <summary>Refuses a write that does not carry the editor's header, which a form posted from another site cannot set.</summary>
    public static bool IsForgedWrite(HttpContext context, out IActionResult? refused)
    {
        refused = null;
        string method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)
            || context.Request.Headers.ContainsKey(NucleusSettingsEditorOptions.RequestHeader))
            return false;

        refused = Result(StatusCodes.Status400BadRequest, new EditorError(
            $"This endpoint only accepts requests carrying the {NucleusSettingsEditorOptions.RequestHeader} header.", []));
        return true;
    }

    internal sealed record ScopeChoice(string Value, string Name);

    internal sealed record SectionList(IReadOnlyList<SettingsSectionInfo> Sections, IReadOnlyList<ScopeChoice> Scopes);

    internal sealed record SaveRequest(List<SettingChange>? Changes);

    internal sealed record EditorError(string Message, IReadOnlyList<string> Errors);
}

/// <summary>
/// The gate on every administrators' endpoint, the script included. No policy means the editor
/// does not exist, so 404 rather than 401. A write must also carry the editor's header, so the API
/// needs no antiforgery token.
/// </summary>
internal sealed class SettingsEditorAuthorizationFilter(
    IOptions<NucleusSettingsEditorOptions> options,
    IAuthorizationService authorization) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        string? policy = options.Value.AuthorizationPolicy;
        if (string.IsNullOrWhiteSpace(policy))
        {
            context.Result = new NotFoundResult();
            return;
        }

        System.Security.Claims.ClaimsPrincipal user = context.HttpContext.User;
        AuthorizationResult result = await authorization.AuthorizeAsync(user, policy);
        if (!result.Succeeded)
        {
            context.Result = user.Identity?.IsAuthenticated == true ? new ForbidResult() : new ChallengeResult();
            return;
        }

        if (EditorApi.IsForgedWrite(context.HttpContext, out IActionResult? refused))
            context.Result = refused;
    }
}

/// <summary>
/// The gate on a user's own settings: someone must be signed in, as the host's
/// <see cref="IUserProvider"/> sees it. The administrators' policy plays no part, in either
/// direction. With no setting opened to users there is nothing here, so 404.
/// </summary>
internal sealed class UserSettingsFilter(IUserProvider users, ISettingsManager manager) : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!manager.Sections.Any(section => section.HasUserSettings))
        {
            context.Result = new NotFoundResult();
            return;
        }

        if (users.Get() is not { } user)
        {
            context.Result = new ChallengeResult();
            return;
        }

        if (EditorApi.IsForgedWrite(context.HttpContext, out IActionResult? refused))
        {
            context.Result = refused;
            return;
        }

        context.HttpContext.Items[typeof(IUser)] = user;
    }
}

/// <summary>Mounts the controllers under the configured prefix: an attribute route is a compile-time constant.</summary>
internal sealed class SettingsEditorRouteConvention(IOptions<NucleusSettingsEditorOptions> options) : IApplicationModelConvention, IConfigureOptions<MvcOptions>
{
    public const string ManageSegment = "_manage";
    public const string UserSegment = "_me";

    public void Configure(MvcOptions mvcOptions) => mvcOptions.Conventions.Add(this);

    public void Apply(ApplicationModel application)
    {
        string prefix = options.Value.NormalisedRoutePrefix.TrimStart('/');
        foreach (ControllerModel controller in application.Controllers)
        {
            Type type = controller.ControllerType.AsType();
            string? segment = type == typeof(SettingsEditorController) ? ManageSegment : type == typeof(UserSettingsController) ? UserSegment : null;
            if (segment is null)
                continue;

            string route = $"{prefix}/{segment}".TrimStart('/');
            foreach (SelectorModel selector in controller.Selectors)
                selector.AttributeRouteModel = new AttributeRouteModel(new RouteAttribute(route));
        }
    }
}
