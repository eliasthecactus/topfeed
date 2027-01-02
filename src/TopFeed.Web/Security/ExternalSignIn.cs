using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace TopFeed.Web.Security;

/// <summary>
/// Sign-in with accounts that are kept elsewhere: Active Directory (name and password on the sign-in page) and Entra ID (at
/// Microsoft). Beside the local accounts, never instead of them. Not registered in a program that only has local accounts.
/// </summary>
public interface IExternalSignIn
{
    /// <summary>People can enter their name and password of Active Directory.</summary>
    bool Directory { get; }

    /// <summary>People can sign in with Microsoft.</summary>
    bool Microsoft { get; }

    bool Available => Directory || Microsoft;

    /// <summary>Checks a name and password in Active Directory. Only asked for names that no local account has.</summary>
    Task<SignInAnswer> SignInAsync(string username, string password, CancellationToken ct);

    /// <summary>The session as it counts now: the role can have changed. Null when it has ended.</summary>
    Task<ExternalSession?> CheckAsync(ExternalSession session, CancellationToken ct);
}

/// <summary>Somebody signed in with an account of Active Directory or Entra ID, as the session cookie keeps it.</summary>
/// <param name="Source"><see cref="ActiveDirectory"/> or <see cref="EntraId"/>.</param>
/// <param name="Id">SID or object ID.</param>
/// <param name="Groups">Of the groups of the person, those that were in the list of who may sign in.</param>
/// <param name="AppRoles">Roles assigned in Entra ID itself (Enterprise applications), from the token.</param>
/// <param name="Since">When the directory last confirmed the person.</param>
public sealed record ExternalSession(string Source, string Id, string Login, string Role, IReadOnlyList<string> Groups, IReadOnlyList<string> AppRoles, DateTimeOffset Since)
{
    public const string ActiveDirectory = "TopFeed.ActiveDirectory";
    public const string EntraId = "TopFeed.EntraId";
    private const string IdClaim = "topfeed:id";
    private const string GroupClaim = "topfeed:group";
    private const string AppRoleClaim = "topfeed:app_role";
    private const string SinceClaim = "topfeed:since";

    public ClaimsPrincipal ToPrincipal() => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, Login),
        new Claim(ClaimTypes.Role, Role),
        new Claim(ClaimTypes.AuthenticationMethod, Source),
        new Claim(IdClaim, Id),
        new Claim(SinceClaim, Since.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
        .. Groups.Select(g => new Claim(GroupClaim, g)),
        .. AppRoles.Select(r => new Claim(AppRoleClaim, r)),
    ], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>Null for a local session, and for one of a version that kept less in it.</summary>
    public static ExternalSession? Read(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.AuthenticationMethod)?.Value is ActiveDirectory or EntraId
        && user.FindFirst(IdClaim)?.Value is { Length: > 0 } id
        && long.TryParse(user.FindFirst(SinceClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var since)
            ? new ExternalSession(user.FindFirst(ClaimTypes.AuthenticationMethod)!.Value, id, user.Identity?.Name ?? id, user.FindFirst(ClaimTypes.Role)?.Value ?? "",
                user.FindAll(GroupClaim).Select(c => c.Value).ToList(), user.FindAll(AppRoleClaim).Select(c => c.Value).ToList(), DateTimeOffset.FromUnixTimeSeconds(since))
            : null;
}
