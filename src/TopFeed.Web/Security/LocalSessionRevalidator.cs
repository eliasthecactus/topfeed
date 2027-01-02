using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace TopFeed.Web.Security;

/// <summary>
/// Checks the user of an open Blazor circuit again every minute, with the same rules as the cookie check
/// (<see cref="AccountEndpoints.ValidateSessionAsync"/>): that one covers new requests, this one pages that are already
/// open. With another role the page is loaded again, and the cookie check gives it the new one.
/// </summary>
public sealed class LocalSessionRevalidator(ILoggerFactory loggerFactory, LocalAdminService admin, IExternalSignIn? external = null)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
    {
        var user = state.User;
        if (user.Identity?.IsAuthenticated != true) return true;
        if (!AccountEndpoints.IsLocalSession(user))
            return ExternalSession.Read(user) is { } session && external is not null && (await external.CheckAsync(session, ct))?.Role == session.Role;
        return await admin.IsSessionValidAsync(user.FindFirst(AccountEndpoints.StampClaim)?.Value, ct);
    }
}
