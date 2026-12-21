using TopFeed.Host.Security;

namespace TopFeed.Host.Docs;

public static class DocsImages
{
    /// <summary>The pictures of the documentation, for the same users as its pages.</summary>
    public static void MapDocsImages(this IEndpointRouteBuilder app)
        => app.MapGet("/docs/assets/{file}", (string file) => DocsLibrary.OpenImage("assets/" + file) is { } image ? Results.Stream(image, "image/png") : Results.NotFound())
            .RequireAuthorization(Policies.Viewer);
}
