using Microsoft.AspNetCore.Http.HttpResults;
using TopFeed.Core.Model;
using TopFeed.Host.Components.Card;
using TopFeed.Host.Security;
using TopFeed.Web.Security;

namespace TopFeed.Host.Card;

/// <summary>
/// The cards for wwwroot/hover-card.js, as a piece of HTML. For the same users as the pages, and asked for only when the
/// mouse rests on a name: a list does not load the details of all its rows.
/// </summary>
public static class HoverCardEndpoints
{
    public const string Root = "/hover";

    public static void MapHoverCards(this IEndpointRouteBuilder app)
    {
        var cards = app.MapGroup(Root).RequireAuthorization(Policies.Viewer).ExcludeFromDescription();
        cards.MapGet("/device/{id:guid}", async (Guid id, HoverCardService s, HttpContext ctx) => Answer(ctx, await s.DeviceAsync(id, ctx.RequestAborted)));
        cards.MapGet("/source/{id:guid}/{source}", async (Guid id, string source, HoverCardService s, HttpContext ctx) =>
            Answer(ctx, Enum.TryParse<SourceKind>(source, out var kind) && Enum.IsDefined(kind) ? await s.SourceAsync(id, kind, ctx.RequestAborted) : null));
        cards.MapGet("/software/{id:guid}", async (Guid id, string? version, HoverCardService s, HttpContext ctx) => Answer(ctx, await s.SoftwareAsync(id, version, ctx.RequestAborted)));
    }

    private static IResult Answer(HttpContext ctx, HoverCard? card)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return card is null ? Results.NotFound() : new RazorComponentResult<HoverCardView>(new { Card = card }) { PreventStreamingRendering = true };
    }
}
