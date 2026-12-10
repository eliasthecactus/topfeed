using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace TopFeed.Host.Security;

/// <summary>
/// Checks the user of an open Blazor circuit again every minute: a local session ends when the password changes, the
/// account is reset or local sign-in is switched off. The cookie check covers new requests; this covers pages that
/// are already open. Entra ID sessions are left to the cookie and Entra.
/// </summary>
public sealed class LocalSessionRevalidator(ILoggerFactory loggerFactory, LocalAdminService admin)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
    {
        var user = state.User;
        if (user.Identity?.IsAuthenticated != true || !AccountEndpoints.IsLocalSession(user)) return true;
        return await admin.IsSessionValidAsync(user.FindFirst(AccountEndpoints.StampClaim)?.Value, ct);
    }
}
