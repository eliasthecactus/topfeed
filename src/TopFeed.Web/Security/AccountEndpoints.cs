using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace TopFeed.Web.Security;

/// <summary>
/// Sign-in, sign-out and first-start setup as plain HTML forms (they must work before any Blazor circuit exists and
/// need a normal HTTP response to set the cookie).
/// </summary>
public static class AccountEndpoints
{
    public const string RateLimit = "account";
    public const string LocalAuthenticationType = "TopFeed.Local";
    /// <summary>Claim with <see cref="LocalAccount.Stamp"/>: a password change or reset ends older sessions.</summary>
    public const string StampClaim = "topfeed:session_stamp";

    public static bool IsLocalSession(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.AuthenticationMethod)?.Value == LocalAuthenticationType;

    /// <summary>A session of a directory gets a new cookie when the last confirmation in it is older than this.</summary>
    private static readonly TimeSpan RenewAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// Cookie check on every request: local sessions end when the password changes or the account is gone, those of Active
    /// Directory and Entra ID when the person may no longer sign in. A changed role counts from here on.
    /// </summary>
    public static async Task ValidateSessionAsync(CookieValidatePrincipalContext ctx)
    {
        if (ctx.Principal is not { } user) return;
        var services = ctx.HttpContext.RequestServices;
        var ct = ctx.HttpContext.RequestAborted;
        if (IsLocalSession(user))
        {
            if (await services.GetRequiredService<LocalAdminService>().IsSessionValidAsync(user.FindFirst(StampClaim)?.Value, ct)) return;
        }
        else if (ExternalSession.Read(user) is { } session && services.GetService<IExternalSignIn>() is { } external && await external.CheckAsync(session, ct) is { } now)
        {
            if (now.Role == session.Role && now.Since - session.Since < RenewAfter) return;
            ctx.ReplacePrincipal(now.ToPrincipal());
            ctx.ShouldRenew = true;
            return;
        }
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>Paths that stay reachable while no administrator exists.</summary>
    private static readonly string[] OpenDuringSetup = ["/setup", "/health", "/api/v1/ingest", "/api/v1/agent", "/api/v1/proxy", "/agent/", "/favicon.svg"];

    /// <summary>Sends every page to the setup form until the administrator exists.</summary>
    public static IApplicationBuilder UseFirstStartSetup(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var admin = ctx.RequestServices.GetRequiredService<LocalAdminService>();
        // With another way to sign in the pages are not forced to the setup form: its admins get in without a local administrator.
        if (!admin.Enabled || ctx.RequestServices.GetService<IExternalSignIn>() is { Available: true } || await admin.ExistsAsync(ctx.RequestAborted) || OpenDuringSetup.Any(p => ctx.Request.Path.StartsWithSegments(p.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
        {
            await next();
            return;
        }
        if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) ctx.Response.Redirect("/setup");
        else ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    });

    /// <summary>Where a failed sign-in with Microsoft ends.</summary>
    public const string SignInFailedPath = "/sign-in-failed";

    /// <summary>Where a sign-in ends when the account has no role in TopFeed.</summary>
    public const string AccessDeniedPath = "/access-denied";

    /// <summary>Starts the sign-in with Microsoft.</summary>
    public const string MicrosoftPath = "/login/microsoft";

    /// <summary>The scheme of the sign-in with Entra ID (OpenIdConnectDefaults.AuthenticationScheme).</summary>
    private const string EntraScheme = "OpenIdConnect";

    public static void MapAccountEndpoints(this WebApplication app)
    {
        var product = app.Services.GetService<Product>() ?? Product.TopFeed;
        var external = app.Services.GetService<IExternalSignIn>();
        app.MapGet("/setup", async (HttpContext ctx, LocalAdminService admin, IAntiforgery antiforgery) =>
        {
            if (!admin.SetupOffered) return Results.NotFound();
            if (await admin.ExistsAsync(ctx.RequestAborted)) return Results.Redirect("/login");
            return Html(SetupPage(product, admin, antiforgery.GetAndStoreTokens(ctx), null, "admin"), admin.SetupWindowOpen ? 200 : 410);
        }).AllowAnonymous();

        app.MapPost("/setup", async (HttpContext ctx, LocalAdminService admin, IAntiforgery antiforgery) =>
        {
            if (!admin.SetupOffered) return Results.NotFound();
            if (await admin.ExistsAsync(ctx.RequestAborted)) return Results.Redirect("/login");
            if (!ctx.Request.HasFormContentType) return Results.Problem("A form is expected (application/x-www-form-urlencoded).", statusCode: StatusCodes.Status415UnsupportedMediaType);
            IFormCollection form;
            try
            {
                if (!await antiforgery.IsRequestValidAsync(ctx))
                    return Html(SetupPage(product, admin, antiforgery.GetAndStoreTokens(ctx), "The form expired. Try again.", "admin"), 400);
                form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            }
            catch (InvalidDataException) { return Results.Problem("The form could not be read.", statusCode: StatusCodes.Status400BadRequest); }
            catch (BadHttpRequestException ex) { return Results.Problem("The form could not be read.", statusCode: ex.StatusCode is >= 400 and < 500 ? ex.StatusCode : StatusCodes.Status400BadRequest); }
            var username = form["username"].ToString();
            var password = form["password"].ToString();
            var error = await admin.CreateAsync(username, password, form["confirm"].ToString(), ctx.Connection.RemoteIpAddress?.ToString(), ctx.RequestAborted);
            if (error is not null) return Html(SetupPage(product, admin, antiforgery.GetAndStoreTokens(ctx), error, username), 400);
            var (_, account) = await admin.VerifyAsync(username, password, ctx.Connection.RemoteIpAddress?.ToString(), ctx.RequestAborted);
            if (account is null) return Results.Redirect("/login");
            await SignInAsync(ctx, account);
            return Results.Redirect("/");
        }).AllowAnonymous().RequireRateLimiting(RateLimit);

        app.MapGet("/login", async (HttpContext ctx, LocalAdminService admin, IAntiforgery antiforgery, string? returnUrl, string? changed) =>
        {
            var (directory, microsoft) = (external?.Directory == true, external?.Microsoft == true);
            if (!admin.Enabled && !directory) return microsoft ? Results.Redirect(MicrosoftAddress(returnUrl)) : Results.NotFound();
            if (ctx.User.Identity?.IsAuthenticated == true) return Results.Redirect(SafeReturnUrl(returnUrl));
            // Without a local administrator: the setup form, or the other ways in (an admin of the directory is not locked
            // out because nobody chose a local password in time).
            var local = admin.Enabled && await admin.ExistsAsync(ctx.RequestAborted);
            if (!local && !directory && !microsoft) return Results.Redirect("/setup");
            return Html(LoginPage(product, antiforgery.GetAndStoreTokens(ctx), null, "", returnUrl, external, form: local || directory,
                setup: !local && admin.SetupOffered && admin.SetupWindowOpen, changed == "1" ? "The password was changed. Sign in with the new password." : null));
        }).AllowAnonymous();

        app.MapPost("/login", async (HttpContext ctx, LocalAdminService admin, IAntiforgery antiforgery) =>
        {
            if (!admin.Enabled && external?.Directory != true) return Results.NotFound();
            // Anything but a form (JSON, no content type) is not a sign-in: 415 instead of an exception in ReadFormAsync.
            if (!ctx.Request.HasFormContentType) return Results.Problem("A form is expected (application/x-www-form-urlencoded).", statusCode: StatusCodes.Status415UnsupportedMediaType);
            IFormCollection form;
            try { form = await ctx.Request.ReadFormAsync(ctx.RequestAborted); }
            catch (InvalidDataException) { return Results.Problem("The form could not be read.", statusCode: StatusCodes.Status400BadRequest); }
            catch (BadHttpRequestException ex) { return Results.Problem("The form could not be read.", statusCode: ex.StatusCode is >= 400 and < 500 ? ex.StatusCode : StatusCodes.Status400BadRequest); }
            var username = form["username"].ToString();
            var returnUrl = form["returnUrl"].ToString();
            if (!await antiforgery.IsRequestValidAsync(ctx))
                return Html(LoginPage(product, antiforgery.GetAndStoreTokens(ctx), "The form expired. Try again.", username, returnUrl, external), 400);
            var answer = await admin.SignInAsync(username, form["password"].ToString(), ctx.Connection.RemoteIpAddress?.ToString(), ctx.RequestAborted);
            if (answer.Account is { } account) await SignInAsync(ctx, account);
            else if (answer.Session is { } session) await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, session.ToPrincipal());
            else
            {
                var message = answer.Result switch
                {
                    SignInResult.LockedOut => "Too many failed attempts. Try again in a few minutes.",
                    SignInResult.Refused or SignInResult.Unavailable when answer.Message is { } reason => reason,
                    _ when external?.Directory == true => $"User name or password is not correct, or your account may not use {product.Name}.",
                    _ => "User name or password is not correct.",
                };
                return Html(LoginPage(product, antiforgery.GetAndStoreTokens(ctx), message, username, returnUrl, external), answer.Result == SignInResult.Unavailable ? 503 : 401);
            }
            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).AllowAnonymous().RequireRateLimiting(RateLimit);

        if (external is not null)
            app.MapGet(MicrosoftPath, (string? returnUrl, string? other) =>
            {
                if (!external.Microsoft) return Results.Redirect("/login");
                var properties = new AuthenticationProperties { RedirectUri = SafeReturnUrl(returnUrl) };
                // Otherwise Microsoft takes the account that is signed in already, which may be the one that was refused.
                if (other == "1") properties.SetParameter("prompt", "select_account");
                return Results.Challenge(properties, [EntraScheme]);
            }).AllowAnonymous();

        // No antiforgery token: the cookie is SameSite=Lax, and the worst case of a forged request is a sign-out.
        // An Entra ID session also ends at Microsoft; otherwise the next page would sign the user in again at once.
        app.MapPost("/logout", (HttpContext ctx, LocalAdminService admin) =>
        {
            var target = admin.Enabled || external?.Directory == true ? "/login" : "/signed-out";
            if (external?.Microsoft == true && ExternalSession.Read(ctx.User)?.Source == ExternalSession.EntraId)
                return Results.SignOut(new AuthenticationProperties { RedirectUri = target },
                    [CookieAuthenticationDefaults.AuthenticationScheme, EntraScheme]);
            return Results.SignOut(new AuthenticationProperties { RedirectUri = target }, [CookieAuthenticationDefaults.AuthenticationScheme]);
        }).AllowAnonymous();

        app.MapGet("/signed-out", () => Html(Page(product, "Signed out", $"""
            <h1>Signed out</h1>
            <p>You are signed out of {product.Name}.</p>
            <p class="alt"><a href="/">Sign in again</a></p>
            """))).AllowAnonymous();

        // Fixed text: what came back from the browser could be written by anyone. The reason is in the log.
        app.MapGet(SignInFailedPath, () => Html(Page(product, "Sign-in failed", """
            <h1>Sign-in failed</h1>
            <p>The sign-in with Microsoft was cancelled, took too long or was refused. You are not signed in.</p>
            <p>If it happens again, ask your administrator: the reason is in the log of TopFeed.</p>
            <p class="alt"><a href="/">Try again</a></p>
            """), 401)).AllowAnonymous();

        app.MapGet(AccessDeniedPath, (HttpContext ctx) => Html(Page(product, "Access denied", ctx.User.Identity?.IsAuthenticated == true
            ? """
            <h1>Access denied</h1>
            <p>Your account may not open this page.</p>
            <form method="post" action="/logout"><button type="submit">Sign out</button></form>
            <p class="alt"><a href="/">Back to the start page</a></p>
            """
            : $"""
            <h1>Access denied</h1>
            <p>Microsoft knows your account, but it may not use {product.Name}. You are not signed in.</p>
            <p>Ask an administrator of {product.Name} to add you or one of your groups on the page Sign-in.</p>
            <p class="alt"><a href="{MicrosoftPath}?other=1">Use another Microsoft account</a></p>
            <p class="alt"><a href="/login">Back to the sign-in page</a></p>
            """), 403)).AllowAnonymous();
    }

    private static Task SignInAsync(HttpContext ctx, LocalAccount account)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, account.Username),
            new Claim(ClaimTypes.Role, account.Role),
            new Claim(ClaimTypes.AuthenticationMethod, LocalAuthenticationType),
            new Claim(StampClaim, account.Stamp),
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        return ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    /// <summary>
    /// Only local paths: no open redirect. No backslash and no control character anywhere: browsers read "\" as "/"
    /// and drop tab, line feed and carriage return from a URL, so "/\tevil.example" or "/\t/evil.example" would leave the site.
    /// </summary>
    public static string SafeReturnUrl(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || url[1] != '/')
        && !url.Any(c => c == '\\' || char.IsControl(c)) ? url : "/";

    private static IResult Html(string html, int status = 200) => Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");

    private static string SetupPage(Product product, LocalAdminService admin, AntiforgeryTokenSet tokens, string? error, string username)
    {
        if (!admin.SetupWindowOpen)
        {
            return Page(product, "Setup time has passed", $"""
                <h1>Setup time has passed</h1>
                <p>The administrator password must be chosen within {admin.SetupWindow.TotalMinutes:0} minutes after {product.Name} starts. This protects a fresh installation from being taken over later by someone else.</p>
                <p><strong>Restart {product.Name}</strong> (for example <code>docker restart {product.Container}</code>) and open this page again.</p>
                """);
        }
        var seconds = Math.Max(0, (int)(admin.SetupDeadline - DateTimeOffset.UtcNow).TotalSeconds);
        return Page(product, $"Set up {product.Name}", $$"""
            <h1>Set up {{product.Name}}</h1>
            <p>Choose the password of the local administrator. This is only possible now, right after the first start.</p>
            <p class="timer" id="timer" data-seconds="{{seconds}}">Time left: <strong id="left"></strong></p>
            {{Error(error)}}
            <form method="post" action="/setup" autocomplete="off">
                <input type="hidden" name="{{E(tokens.FormFieldName)}}" value="{{E(tokens.RequestToken)}}" />
                <label for="username">User name</label>
                <input id="username" name="username" value="{{E(username)}}" required minlength="3" maxlength="64" autocomplete="username" />
                <label for="password">Password</label>
                <input id="password" name="password" type="password" required minlength="{{LocalAdminService.MinPasswordLength}}" maxlength="{{LocalAdminService.MaxPasswordLength}}" autocomplete="new-password" autofocus />
                <p class="hint">At least {{LocalAdminService.MinPasswordLength}} characters. A long passphrase is best.</p>
                <label for="confirm">Repeat password</label>
                <input id="confirm" name="confirm" type="password" required minlength="{{LocalAdminService.MinPasswordLength}}" maxlength="{{LocalAdminService.MaxPasswordLength}}" autocomplete="new-password" />
                <button type="submit">Create administrator</button>
            </form>
            <script src="/setup/timer.js"></script>
            """);
    }

    private static string MicrosoftAddress(string? returnUrl) => SafeReturnUrl(returnUrl) is var url && url == "/" ? MicrosoftPath : $"{MicrosoftPath}?returnUrl={Uri.EscapeDataString(url)}";

    /// <param name="form">False when there is no account a name and password could belong to: only Microsoft is left.</param>
    /// <param name="setup">The local administrator can still be set up.</param>
    private static string LoginPage(Product product, AntiforgeryTokenSet tokens, string? error, string username, string? returnUrl, IExternalSignIn? external, bool form = true, bool setup = false, string? notice = null) => Page(product, "Sign in", $$"""
        <h1>Sign in to {{product.Name}}</h1>
        {{(notice is null ? "" : $"<p>{E(notice)}</p>")}}
        {{(setup ? """<p>No local administrator has been set up. You can still <a href="/setup">set it up now</a>.</p>""" : "")}}
        {{Error(error)}}
        {{(form ? LoginForm(tokens, username, returnUrl, external?.Directory == true) : "")}}
        {{(external?.Microsoft == true ? $"""<p class="alt"><a href="{E(MicrosoftAddress(returnUrl))}">Sign in with Microsoft</a></p>""" : "")}}
        """);

    private static string LoginForm(AntiforgeryTokenSet tokens, string username, string? returnUrl, bool directory) => $$"""
        <form method="post" action="/login">
            <input type="hidden" name="{{E(tokens.FormFieldName)}}" value="{{E(tokens.RequestToken)}}" />
            <input type="hidden" name="returnUrl" value="{{E(SafeReturnUrl(returnUrl))}}" />
            <label for="username">User name</label>
            <input id="username" name="username" value="{{E(username)}}" required maxlength="256" autocomplete="username" {{(username.Length == 0 ? "autofocus" : "")}} />
            {{(directory ? """<p class="hint">Your Windows account, or a local account.</p>""" : "")}}
            <label for="password">Password</label>
            <input id="password" name="password" type="password" required maxlength="{{LocalAdminService.MaxPasswordLength}}" autocomplete="current-password" {{(username.Length == 0 ? "" : "autofocus")}} />
            <button type="submit">Sign in</button>
        </form>
        """;

    private static string Error(string? error) => error is null ? "" : $"""<p class="error" role="alert">{E(error)}</p>""";

    private static string Page(Product product, string title, string body) => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <meta name="robots" content="noindex" />
            <title>{{E(title)}} · {{product.Name}}</title>
            <link rel="icon" type="image/svg+xml" href="/favicon.svg" />
            <style>
                :root { --bg: #f5f5f5; --card: #ffffff; --text: #242424; --muted: #616161; --border: #d1d1d1; --brand: #0f6cbd; --brand-hover: #115ea3; --error-bg: #fde7e9; --error-text: #8a1c24; --code: #f0f0f0; }
                @media (prefers-color-scheme: dark) {
                    :root { --bg: #141414; --card: #1f1f1f; --text: #ffffff; --muted: #adadad; --border: #424242; --brand: #479ef5; --brand-hover: #62abf5; --error-bg: #3f1b1f; --error-text: #f6b6bb; --code: #2b2b2b; }
                    button { color: #0a0a0a !important; }
                }
                * { box-sizing: border-box; }
                body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center; padding: 16px; background: var(--bg); color: var(--text); font: 14px/1.45 "Segoe UI", system-ui, -apple-system, sans-serif; }
                main { width: 100%; max-width: 400px; background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 28px; }
                .brand { display: flex; align-items: center; gap: 8px; font-weight: 600; margin-bottom: 20px; color: var(--muted); }
                h1 { font-size: 22px; line-height: 1.25; margin: 0 0 12px; font-weight: 600; }
                p { margin: 0 0 12px; color: var(--muted); }
                p strong { color: var(--text); }
                label { display: block; margin: 14px 0 4px; font-weight: 600; }
                input:not([type=hidden]) { width: 100%; padding: 8px 10px; font: inherit; color: var(--text); background: var(--card); border: 1px solid var(--border); border-radius: 4px; }
                input:focus-visible, button:focus-visible, a:focus-visible { outline: 2px solid var(--brand); outline-offset: 1px; }
                button { width: 100%; margin-top: 20px; padding: 9px 12px; font: inherit; font-weight: 600; color: #ffffff; background: var(--brand); border: 0; border-radius: 4px; cursor: pointer; }
                button:hover { background: var(--brand-hover); }
                .hint { font-size: 12px; margin: 4px 0 0; }
                .timer { font-variant-numeric: tabular-nums; }
                .error { background: var(--error-bg); color: var(--error-text); border-radius: 4px; padding: 8px 10px; }
                .alt { margin: 16px 0 0; text-align: center; }
                a { color: var(--brand); }
                code { background: var(--code); padding: 1px 5px; border-radius: 3px; font-size: 13px; overflow-wrap: anywhere; }
            </style>
        </head>
        <body>
            <main>
                <div class="brand"><img src="/favicon.svg" alt="" width="22" height="22" /><span>{{product.Name}}</span></div>
                {{body}}
            </main>
        </body>
        </html>
        """;
}
