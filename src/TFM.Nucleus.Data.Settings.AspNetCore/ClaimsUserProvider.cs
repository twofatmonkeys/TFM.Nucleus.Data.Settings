using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TFM.Nucleus.Data.Settings.AspNetCore;

/// <summary>A user read from the claims of a signed-in principal.</summary>
public sealed record ClaimsUser(Guid ID, string Upn, string? FirstName, string? LastName, string DisplayName) : IUser
{
    private static readonly string[] IdClaims = ["sub", ClaimTypes.NameIdentifier, "oid", "http://schemas.microsoft.com/identity/claims/objectidentifier"];
    private static readonly string[] UpnClaims = ["upn", ClaimTypes.Upn, "preferred_username", "email", ClaimTypes.Email, ClaimTypes.Name];
    private static readonly string[] FirstNameClaims = ["given_name", ClaimTypes.GivenName];
    private static readonly string[] LastNameClaims = ["family_name", ClaimTypes.Surname];
    private static readonly string[] DisplayNameClaims = ["name", ClaimTypes.Name];

    /// <summary>
    /// The user a principal is, or null when it is not signed in or carries no subject that is a
    /// Guid: a user's ID is one, so a sign-in whose subject is something else needs a provider of
    /// the host's own to map it.
    /// </summary>
    public static ClaimsUser? From(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true || !Guid.TryParse(First(principal, IdClaims), out Guid id))
            return null;

        string? first = First(principal, FirstNameClaims), last = First(principal, LastNameClaims);
        string upn = First(principal, UpnClaims) ?? id.ToString("D");
        string? display = First(principal, DisplayNameClaims);
        if (string.IsNullOrWhiteSpace(display))
            display = string.Join(' ', new[] { first, last }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return new ClaimsUser(id, upn, first, last, string.IsNullOrWhiteSpace(display) ? upn : display);
    }

    private static string? First(ClaimsPrincipal principal, string[] types)
    {
        foreach (string type in types)
        {
            if (principal.FindFirst(type)?.Value is { Length: > 0 } value)
                return value;
        }

        return null;
    }
}

/// <summary>
/// The user provider a host gets when it registers none of its own: whoever the current request is
/// signed in as, by their claims. It knows nobody else, so <see cref="GetAsync"/> answers only for
/// that user; a host with a directory of users registers its own <see cref="IUserProvider"/>.
/// </summary>
internal sealed class ClaimsUserProvider(IHttpContextAccessor accessor, ILogger<ClaimsUserProvider> logger) : IUserProvider
{
    private static int _warned;

    public IUser? Get()
    {
        ClaimsPrincipal? principal = accessor.HttpContext?.User;
        ClaimsUser? user = ClaimsUser.From(principal);
        if (user is null && principal?.Identity?.IsAuthenticated == true && Interlocked.Exchange(ref _warned, 1) == 0)
        {
            logger.LogWarning(
                "A signed-in principal carries no subject claim that is a Guid, so it is not a user to per-user settings. Register an IUserProvider that maps this sign-in's users to their IDs.");
        }

        return user;
    }

    public async Task<IUser> GetRequiredAsync(CancellationToken cancellationToken = default)
    {
        if (Get() is { } user)
            return user;

        // A challenge is a redirect that ends this request; the user arrives with the next one.
        if (accessor.HttpContext is { Response.HasStarted: false } context)
            await context.ChallengeAsync();
        throw new UserRequiredException();
    }

    public Task<IUser?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Get() is { } user && user.ID == id ? user : null);
}
