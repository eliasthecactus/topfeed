namespace TopFeed.Web.Security;

/// <summary>Headers that tell the browser what a page of TopFeed may do.</summary>
public static class SecurityHeaders
{
    /// <summary>
    /// Scripts come from TopFeed's own files only: no inline script, no eval, nothing from other hosts. Names and texts
    /// reported by agents and other systems are shown everywhere, so this is the second line behind their encoding.
    /// Styles may be inline: Fluent UI and Mermaid set them on elements.
    /// </summary>
    public static string ContentPolicy(bool microsoft, bool development) => string.Join("; ",
        "default-src 'self'",
        "script-src 'self'",
        "style-src 'self' 'unsafe-inline'",
        "img-src 'self' data: blob:",
        "font-src 'self' data:",
        // "dotnet watch" connects to a port of its own to refresh the browser.
        development ? "connect-src 'self' ws://localhost:* wss://localhost:* http://localhost:* https://localhost:*" : "connect-src 'self'",
        "object-src 'none'",
        "base-uri 'self'",
        // The sign-out form is redirected to Microsoft, and from there possibly to the organisation's own sign-in.
        microsoft ? "form-action 'self' https:" : "form-action 'self'",
        "frame-ancestors 'none'");

    public static IApplicationBuilder UseSecurityHeaders(this WebApplication app)
    {
        var external = app.Services.GetService<IExternalSignIn>();
        var (policy, withMicrosoft) = (ContentPolicy(false, app.Environment.IsDevelopment()), ContentPolicy(true, app.Environment.IsDevelopment()));
        return app.Use((ctx, next) =>
        {
            var headers = ctx.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = external?.Microsoft == true ? withMicrosoft : policy;
            return next(ctx);
        });
    }
}
