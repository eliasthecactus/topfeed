using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.Intune;

namespace TopFeed.Infrastructure.Sources.AzureVms;

/// <summary>A subscription the app can read.</summary>
public sealed record AzureSubscription(string Id, string Name);

/// <summary>Azure Resource Manager: the readable subscriptions and Resource Graph queries over them. Only reads.</summary>
internal sealed class AzureResourceGraph(GraphClient arm)
{
    public const string Scope = "https://management.azure.com/.default";
    public static readonly Uri BaseUri = new("https://management.azure.com/");
    private static readonly Uri SubscriptionsUri = new(BaseUri, "subscriptions?api-version=2022-12-01");
    private static readonly Uri QueryUri = new(BaseUri, "providers/Microsoft.ResourceGraph/resources?api-version=2024-04-01");
    /// <summary>Rows per page: the most Resource Graph returns.</summary>
    private const int PageSize = 1000;
    /// <summary>Subscriptions per query. Microsoft recommends fewer than 300.</summary>
    internal const int SubscriptionsPerQuery = 200;
    /// <summary>Guards against an endless list.</summary>
    private const int MaxPages = 1000;

    public async Task<IReadOnlyList<AzureSubscription>> SubscriptionsAsync(CancellationToken ct)
    {
        var result = new List<AzureSubscription>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var uri = SubscriptionsUri; ;)
        {
            var page = await arm.GetAsync(uri, ct).ConfigureAwait(false);
            foreach (var s in page.Array("value"))
                if (s.Str("subscriptionId") is { } id) result.Add(new AzureSubscription(id, s.Str("displayName") ?? id));
            if (page.Str("nextLink") is not { } next) return result;
            if (!seen.Add(next) || seen.Count > MaxPages) throw new SourceApiException("Azure returned a repeating nextLink for the subscriptions.");
            if (!Uri.TryCreate(next, UriKind.Absolute, out uri!) || uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(uri.Host, BaseUri.Host, StringComparison.OrdinalIgnoreCase))
                throw new SourceApiException("The Azure nextLink points outside management.azure.com over HTTPS.");
        }
    }

    /// <summary>
    /// All rows of a query. A failed page throws, so no partial list is ever taken as complete. The query must sort by a
    /// unique column: without an order the pages can overlap.
    /// </summary>
    /// <returns>The rows, and false when Resource Graph cut the result off.</returns>
    public async Task<(IReadOnlyList<JsonElement> Rows, bool Complete)> QueryAsync(string query, IReadOnlyList<string> subscriptions, CancellationToken ct)
    {
        var rows = new List<JsonElement>();
        var complete = true;
        foreach (var chunk in subscriptions.Chunk(SubscriptionsPerQuery))
        {
            string? skipToken = null;
            for (var pages = 1; ; pages++)
            {
                var options = new Dictionary<string, object> { ["resultFormat"] = "objectArray", ["$top"] = PageSize };
                if (skipToken is not null) options["$skipToken"] = skipToken;
                var page = await arm.PostAsync(QueryUri, new { subscriptions = chunk, query, options }, ct).ConfigureAwait(false);
                rows.AddRange(page.Array("data"));
                var next = page.Str("$skipToken");
                if (next is null)
                {
                    if (string.Equals(page.Str("resultTruncated"), "true", StringComparison.OrdinalIgnoreCase)) complete = false;
                    break;
                }
                if (next == skipToken) throw new SourceApiException("Azure Resource Graph returned the same page token twice.");
                if (pages >= MaxPages) { complete = false; break; }
                skipToken = next;
            }
        }
        return (rows, complete);
    }
}
