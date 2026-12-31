using Microsoft.AspNetCore.Http.HttpResults;
using TopFeed.Host.Components.Card;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Card;

/// <summary>
/// The page TOPdesk shows in the Web content widget of an asset. The session of TopFeed does not reach a frame inside another
/// site, so the address carries a key for this one asset instead (<see cref="AssetCardSigner"/>). It is the only page that
/// may be shown in a frame, only while the card is switched on, and only by the TOPdesk addresses an admin entered.
/// </summary>
public static class AssetCardEndpoints
{
    public const string Path = "/embed/asset";
    public const string RateLimit = "asset-card";

    public static void MapAssetCard(this WebApplication app) =>
        app.MapGet(Path, HandleAsync).RequireRateLimiting(RateLimit).AllowAnonymous().InArea(AccessArea.Card).ExcludeFromDescription();

    /// <summary>The address for the widget, up to where the field with the card key goes.</summary>
    public static string WidgetAddress(string baseUri) => baseUri.TrimEnd('/') + Path + "?key=";

    /// <summary>Nothing but TopFeed's own style sheet and images: the card has no script and no form.</summary>
    public static string ContentPolicy(IReadOnlyList<string> origins) =>
        $"default-src 'none'; style-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors {string.Join(' ', origins)}";

    // The key is in the query and not in the path: the request log has only the path.
    private static async Task<IResult> HandleAsync(HttpContext ctx, SettingsStore settings, AssetCardKeys keys, AssetCardService cards, IHostEnvironment environment, string? key)
    {
        var ct = ctx.RequestAborted;
        ctx.Response.Headers.CacheControl = "no-store";
        var config = await settings.CardAsync(ct);
        var origins = config.Enabled ? config.AllowedOrigins(environment.IsDevelopment()) : [];
        if (origins.Count == 0) return Results.Text("The TopFeed card is switched off.", statusCode: StatusCodes.Status404NotFound);
        if (!ctx.Request.IsHttps && !environment.IsDevelopment())
            return Results.Text("The TopFeed card is only available over HTTPS. Behind a reverse proxy, let TopFeed trust the proxy (Certificates page).", statusCode: StatusCodes.Status403Forbidden);

        ctx.Response.Headers.Remove("X-Frame-Options"); // it cannot name an address; browsers follow frame-ancestors
        ctx.Response.Headers.ContentSecurityPolicy = ContentPolicy(origins);
        var assetId = string.IsNullOrWhiteSpace(key) ? null : (await keys.CurrentAsync(ct))?.AssetIdOf(key.Trim());
        var card = assetId is null ? null : await cards.LoadAsync(assetId, config.ShowRemoteAccess, ct);
        return new RazorComponentResult<CardPage>(new { Card = card, KeyValid = assetId is not null })
        {
            PreventStreamingRendering = true,
            StatusCode = card is null ? StatusCodes.Status404NotFound : StatusCodes.Status200OK,
        };
    }
}
