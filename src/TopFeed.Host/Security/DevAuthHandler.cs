using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TopFeed.Host.Security;

/// <summary>
/// Development-only authentication: every request is a local admin. Used when no Entra ID app is configured.
/// Program.cs refuses to start with this handler outside the Development environment.
/// </summary>
public sealed class DevAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "DevAuth";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "local-admin"),
            new Claim(ClaimTypes.Role, Roles.Admin),
        ], Scheme);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme)));
    }
}

public static class Roles
{
    public const string Admin = "TopFeed.Admin";
    public const string Viewer = "TopFeed.Viewer";
}

public static class Policies
{
    public const string Admin = "admin";
    public const string Viewer = "viewer";
}
