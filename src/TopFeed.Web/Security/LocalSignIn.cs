using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace TopFeed.Web.Security;

/// <summary>The session cookie and the first start of a program with local accounts.</summary>
public static class LocalSignIn
{
    /// <param name="localAccounts">Whether local accounts can sign in: only then there is a sign-in page.</param>
    public static void ConfigureSession(CookieAuthenticationOptions o, string cookie, bool secure, bool localAccounts)
    {
        o.Cookie.Name = cookie;
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = secure ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.AccessDeniedPath = "/access-denied";
        if (localAccounts)
        {
            o.LoginPath = "/login";
            o.ReturnUrlParameter = "returnUrl";
        }
        // API endpoints return 401/403 instead of redirecting to HTML sign-in / access-denied pages.
        o.Events.OnRedirectToLogin = ApiGets(StatusCodes.Status401Unauthorized, o.Events.OnRedirectToLogin);
        o.Events.OnRedirectToAccessDenied = ApiGets(StatusCodes.Status403Forbidden, o.Events.OnRedirectToAccessDenied);
        // Local sessions end when the password changes, the account is reset, or local sign-in is switched off.
        var previous = o.Events.OnValidatePrincipal;
        o.Events.OnValidatePrincipal = async ctx =>
        {
            await previous(ctx);
            if (ctx.Principal is not null) await AccountEndpoints.ValidateLocalSessionAsync(ctx);
        };
    }

    private static Func<RedirectContext<CookieAuthenticationOptions>, Task> ApiGets(int status, Func<RedirectContext<CookieAuthenticationOptions>, Task> otherwise) => ctx =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) return otherwise(ctx);
        ctx.Response.StatusCode = status;
        return Task.CompletedTask;
    };

    /// <summary>Resets or creates the administrator when the configuration says so, and starts the time for the setup page with the server.</summary>
    public static async Task PrepareAdministratorAsync(this WebApplication app)
    {
        var admin = app.Services.GetRequiredService<LocalAdminService>();
        var product = app.Services.GetService<Product>() ?? Product.TopFeed;
        if (app.Configuration.GetValue("LocalAdmin:Reset", false)) await admin.ResetAsync();
        await admin.ProvisionFromConfigurationAsync(app.Configuration);
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            admin.StartSetupWindow();
            if (!admin.ExistsAsync().AsTask().GetAwaiter().GetResult())
                app.Logger.LogWarning("No administrator yet. Open {Product} in a browser within {Minutes} minutes (until {Deadline:HH:mm:ss} UTC) and choose the password. After that a restart is needed.",
                    product.Name, admin.SetupWindow.TotalMinutes, admin.SetupDeadline);
        });
    }
}
