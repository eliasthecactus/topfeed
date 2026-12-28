using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record SoftwareStats(int Versions, int Created, int GridsWritten, int MarkedUnused, int Removed = 0, int Linked = 0, string? LinkCheckError = null,
    int GridsCompared = 0, string? GridCheckError = null, int UnsettledGrids = 0, int Found = 0, int Ambiguous = 0, string? ListError = null);

/// <summary>A software asset as the list of the run shows it: archived, and whether its removal checkbox is ticked.</summary>
/// <param name="CardKeyListed">The list has the field of the card key (it can be left out with the setting "Field IDs to read").</param>
internal sealed record SoftwareAssetState(bool Archived, bool Marked, bool CardKeyListed = false, string? CardKey = null);

/// <summary>The software assets TOPdesk has, as listed once per run. <see cref="Error"/> when the list could not be read.</summary>
internal sealed record SoftwareAssetList(Dictionary<string, SoftwareAssetState>? InTopdesk, HashSet<Guid> Gone, SoftwareAssetFinder? Finder, string? Error);

/// <summary>
/// One TOPdesk Software asset per product + version, with a data grid of the active devices that have it (spec 11.4).
/// New software is created without alerts.
/// </summary>
public static class SoftwarePublisher
{
    /// <summary>Versions published per round. Tests lower it to prove that the result does not depend on it.</summary>
    internal static int BatchSize { get; set; } = 128;

    /// <param name="softwareTemplate">Without a software template nothing is published.</param>
    public static Task<SoftwareStats> PublishAsync(TopFeedDbContext db, ITopdeskClient client, ActionDispatcher actions,
        TopdeskMappingConfig mapping, RulesConfig rules, string? softwareTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>> integrationsBySource, DateTimeOffset now, CancellationToken ct,
        SyncProgress? progress = null, AssetCardSigner? cardKeys = null) =>
        softwareTemplate is null ? Task.FromResult(new SoftwareStats(0, 0, 0, 0))
            : new SoftwarePublication(db, client, actions, mapping, rules, softwareTemplate, integrationsBySource, now, progress, cardKeys, ct).RunAsync();

    /// <summary>
    /// Lists the software assets once per run. Versions whose asset is no longer in TOPdesk (deleted there; an archived
    /// asset still counts as there) lose the link, so the run creates the asset again while devices have the version. When
    /// the list cannot be read, or it would unlink most versions at once (a list cut short, another template chosen),
    /// nothing is unlinked. The assets no version has are kept in the <see cref="SoftwareAssetFinder"/>: a version without an
    /// asset may be one of them.
    /// </summary>
    internal static async Task<SoftwareAssetList> ListAssetsAsync(
        TopFeedDbContext db, ITopdeskClient client, string softwareTemplate, TopdeskMappingConfig mapping, RulesConfig rules, CancellationToken ct)
    {
        if (!await db.SoftwareVersions.AnyAsync(ct)) return new(null, [], null, null);
        var linked = await db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => new { v.Id, v.TopdeskAssetId }).ToListAsync(ct);
        var markField = mapping.SoftwareRemovalFieldId.Trim();
        var keyField = mapping.SoftwareCardKeyFieldId.Trim();
        var inTopdesk = new Dictionary<string, SoftwareAssetState>(StringComparer.OrdinalIgnoreCase);
        var finder = new SoftwareAssetFinder(mapping, rules.ToSoftwareRules());
        try
        {
            await foreach (var a in client.GetAssetsAsync([softwareTemplate], null, ct))
            {
                string? key = null;
                var keyListed = keyField.Length > 0 && a.Fields.TryGetValue(keyField, out key);
                inTopdesk[a.Id] = new SoftwareAssetState(a.Archived, markField.Length > 0 && IsTicked(a.Fields.GetValueOrDefault(markField)), keyListed, key);
                finder.Add(a);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new(null, [], null, ex.Message);
        }
        foreach (var v in linked) finder.Take(v.TopdeskAssetId!);
        var gone = linked.Where(v => !inTopdesk.ContainsKey(v.TopdeskAssetId!)).Select(v => v.Id).ToHashSet();
        if (gone.Count == 0 || (gone.Count > 10 && gone.Count * 2 > linked.Count)) return new(inTopdesk, [], finder, null);
        await db.SoftwareVersions.Where(v => gone.Contains(v.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(v => v.TopdeskAssetId, (string?)null).SetProperty(v => v.GridHash, (string?)null).SetProperty(v => v.LinksHash, (string?)null)
            .SetProperty(v => v.Status, "active").SetProperty(v => v.RemovalMarkField, (string?)null).SetProperty(v => v.Adopted, false), ct);
        return new(inTopdesk, gone, finder, null);
    }

    private static bool IsTicked(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>Shorter names tried when TOPdesk refuses a name as too long and does not say how long it may be.</summary>
    internal static readonly int[] NameFallbackLengths = [100, 80, 64, 50, 40, 32, 24, 20, 16];

    /// <summary>
    /// "Product Version" in at most <paramref name="max"/> characters. The version stays whole, so the versions of a
    /// product keep names of their own; the product is cut at a word and marked with "…". A version too long for that
    /// is cut with the rest.
    /// </summary>
    public static string FitName(string product, string version, int max)
    {
        var full = $"{product} {version}".Trim();
        if (full.Length <= max) return full;
        var room = max - version.Length - 2;   // a space and "…"
        if (room < 8) return full[..Math.Max(1, max - 1)].TrimEnd() + "…";
        var cut = product[..Math.Min(room, product.Length)];
        var space = cut.LastIndexOf(' ');
        if (space >= room / 2) cut = cut[..space];
        return $"{cut.TrimEnd()}… {version}";
    }

    internal static bool NameTooLong(TopdeskApiException ex) =>
        ex.StatusCode == System.Net.HttpStatusCode.BadRequest && ex.FieldErrors().Any(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase));

    internal static string? Sanitize(string? s, int max)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
