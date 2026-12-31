using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using TopFeed.Host.Components.Dashboards;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Dashboards;

/// <summary>
/// The page behind a dashboard link, for a browser or a screen in the office. The token in the address is the only way in.
/// Without a valid one there is nothing: the same empty answer for no token, a wrong, a revoked and an expired one, and
/// over plain HTTP. The Dashboards page tells an admin what is wrong, this one never does.
/// </summary>
public static class DashboardEndpoints
{
    public const string Path = "/view";
    public const string RateLimit = "dashboard";

    /// <summary>Only TopFeed's own style sheet and script, no form, not in a frame. The script only asks this address again.</summary>
    public const string ContentPolicy = "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static void MapDashboardLinks(this WebApplication app) =>
        app.MapGet(Path, HandleAsync).RequireRateLimiting(RateLimit).AllowAnonymous().InArea(AccessArea.Dashboards).ExcludeFromDescription();

    public static string Address(string baseUri, string token) => $"{baseUri.TrimEnd('/')}{Path}?key={token}";

    // The key is in the query and not in the path: the request log has only the path.
    private static async Task<IResult> HandleAsync(HttpContext ctx, DashboardLinkService links, DashboardService dashboards, IHostEnvironment environment, string? key, string? n, string? stay)
    {
        var ct = ctx.RequestAborted;
        ctx.Response.Headers.CacheControl = "no-store";
        if (!ctx.Request.IsHttps && !environment.IsDevelopment()) return Results.NotFound();
        if (await links.FindAsync(key?.Trim(), ct) is not { } link) return Results.NotFound();
        // A dashboard that was deleted is left out; a link without any has nothing to show.
        var all = (await dashboards.ListAsync(ct)).ToDictionary(d => d.Id);
        var shown = link.DashboardIds.Where(all.ContainsKey).Select(id => all[id]).ToList();
        if (shown.Count == 0) return Results.NotFound();

        var at = int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= shown.Count ? number : 1;
        ctx.Response.Headers.ContentSecurityPolicy = ContentPolicy;
        return new RazorComponentResult<DashboardPage>(new
        {
            Link = link, Names = shown.Select(d => d.Name).ToList(), Number = at, Stay = stay == "1", Key = key!.Trim(),
            View = await dashboards.ViewAsync(shown[at - 1], ct: ct),
        }) { PreventStreamingRendering = true };
    }
}
