using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Keeps the software catalog tidy: current product names and no products that nothing reports any more.</summary>
public static class ProductCatalog
{
    /// <summary>
    /// Brings a stored product's name and publisher up to date with what is reported now. Only when the stored values
    /// are worse, so two sources that name a product differently do not rename it back and forth: a missing publisher,
    /// a name the current name rules would clean ("DBeaver 25.0.5 (current user)"), a name that is the reported one
    /// plus a leftover ("7-Zip 23.01 ( edition)", stored by earlier rules, for "7-Zip"), or a Store package's identity
    /// name ("Microsoft.PowerAutomateDesktop") where a readable name is reported now. A name only ever gets shorter or
    /// readable, so it settles.
    /// </summary>
    public static void Refresh(TopFeedDbContext db, SoftwareProductEntity product, ProductKey reported)
    {
        var stored = product.DisplayName;
        var name = stored != reported.DisplayName && reported.DisplayName.Length > 0
                   && (SoftwareNormalizer.CleanName(stored) != stored
                       || stored.StartsWith(reported.DisplayName + " ", StringComparison.OrdinalIgnoreCase)
                       || IsPackageIdentity(stored) && !IsPackageIdentity(reported.DisplayName));
        var publisher = product.Publisher is null && reported.Publisher is not null;
        if (!name && !publisher) return;
        db.Tracked(product);
        if (name) product.DisplayName = reported.DisplayName;
        if (publisher) product.Publisher = reported.Publisher;
    }

    private static bool IsPackageIdentity(string name) => !name.Contains(' ') && name.Contains('.');

    /// <summary>
    /// The key a product has by its name and publisher, whatever key identifies it (an MSI upgrade code, a Store package).
    /// Two products with the same name and publisher are one product: 7-Zip from the MSI on one machine and from the EXE
    /// installer on another.
    /// </summary>
    public static string NameKey(string? publisher, string displayName) =>
        $"name:{(publisher ?? "").Trim().ToLowerInvariant()}|{displayName.Trim().ToLowerInvariant()}";

    /// <summary>The products by their key and also by <see cref="NameKey"/>; a product's own key wins over another one's name.</summary>
    public static Dictionary<string, SoftwareProductEntity> Index(IEnumerable<SoftwareProductEntity> products)
    {
        var list = products.ToList();
        var index = new Dictionary<string, SoftwareProductEntity>(StringComparer.Ordinal);
        foreach (var p in list) index.TryAdd(p.ProductKey, p);
        foreach (var p in list) index.TryAdd(NameKey(p.Publisher, p.DisplayName), p);
        return index;
    }

    /// <summary>The stored product for a reported one: by its key, else by its name and publisher.</summary>
    public static bool TryFind(Dictionary<string, SoftwareProductEntity> index, ProductKey reported, out SoftwareProductEntity product) =>
        index.TryGetValue(reported.Key, out product!) || index.TryGetValue(NameKey(reported.Publisher, reported.DisplayName), out product!);

    /// <summary>Adds a new product to an <see cref="Index"/>.</summary>
    public static void Add(Dictionary<string, SoftwareProductEntity> index, SoftwareProductEntity product)
    {
        index[product.ProductKey] = product;
        index.TryAdd(NameKey(product.Publisher, product.DisplayName), product);
    }

    /// <summary>
    /// Merges products with the same name and publisher (<see cref="NameKey"/>) into one. The one that keeps its ID and
    /// settings is the one with TOPdesk software assets, else the oldest. Versions move over; a version both have becomes
    /// one, with the installations of both and the TOPdesk asset of the one that kept it (the other one's asset, if it had
    /// its own, stays in TOPdesk untouched and is listed in <see cref="MergeResult.LeftInTopdesk"/>).
    /// </summary>
    public static async Task<MergeResult> MergeSameNamedAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var products = await db.SoftwareProducts.AsNoTracking().Select(p => new { p.Id, p.Publisher, p.DisplayName, p.CreatedAt }).ToListAsync(ct);
        var groups = products.GroupBy(p => NameKey(p.Publisher, p.DisplayName)).Where(g => g.Count() > 1).ToList();
        if (groups.Count == 0) return new(0, []);

        var ids = groups.SelectMany(g => g.Select(p => p.Id)).ToList();
        var versions = await db.SoftwareVersions.Where(v => ids.Contains(v.ProductId)).ToListAsync(ct);
        var versionIds = versions.Select(v => v.Id).ToList();
        var deviceRows = await db.DeviceSoftware.Where(s => versionIds.Contains(s.VersionId)).ToListAsync(ct);
        var clusterRows = await db.ClusterSoftware.Where(s => versionIds.Contains(s.VersionId)).ToListAsync(ct);
        var left = new List<string>();
        var merged = 0;
        foreach (var g in groups)
        {
            var keep = g.OrderByDescending(p => versions.Any(v => v.ProductId == p.Id && v.TopdeskAssetId != null))
                .ThenBy(p => p.CreatedAt).ThenBy(p => p.Id).First();
            foreach (var gone in g.Where(p => p.Id != keep.Id))
            {
                foreach (var v in versions.Where(v => v.ProductId == gone.Id).ToList())
                {
                    var same = versions.FirstOrDefault(x => x.ProductId == keep.Id && string.Equals(x.Version, v.Version, StringComparison.Ordinal));
                    if (same is null) { v.ProductId = keep.Id; continue; }
                    // One version: the installations of both, the sources of both, one TOPdesk asset.
                    foreach (var row in deviceRows.Where(r => r.VersionId == v.Id).ToList())
                    {
                        db.DeviceSoftware.Remove(row);
                        if (!deviceRows.Any(r => r.VersionId == same.Id && r.DeviceId == row.DeviceId))
                        {
                            var moved = new DeviceSoftwareEntity { DeviceId = row.DeviceId, VersionId = same.Id, Source = row.Source, LastSeenAt = row.LastSeenAt, MissingSince = row.MissingSince, MissingCount = row.MissingCount };
                            db.DeviceSoftware.Add(moved);
                            deviceRows.Add(moved);
                        }
                    }
                    foreach (var row in clusterRows.Where(r => r.VersionId == v.Id).ToList())
                    {
                        db.ClusterSoftware.Remove(row);
                        if (!clusterRows.Any(r => r.VersionId == same.Id && r.ClusterId == row.ClusterId))
                        {
                            var moved = new ClusterSoftwareEntity { ClusterId = row.ClusterId, VersionId = same.Id, Source = row.Source, LastSeenAt = row.LastSeenAt };
                            db.ClusterSoftware.Add(moved);
                            clusterRows.Add(moved);
                        }
                    }
                    same.SourcesCsv = string.Join(',', same.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Concat(v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct());
                    if (same.TopdeskAssetId is null && v.TopdeskAssetId is not null) { same.TopdeskAssetId = v.TopdeskAssetId; same.Status = v.Status; same.Adopted = v.Adopted; }
                    else if (v.TopdeskAssetId is not null) left.Add(v.TopdeskAssetId);
                    same.GridHash = null;   // the list of devices is written again
                    // The links too, and those of the link type before if another one is chosen.
                    if ((same.LinksHash ?? v.LinksHash) is { } links) same.LinksHash = links.Split(':')[0] + ":";
                    db.SoftwareVersions.Remove(v);
                    versions.Remove(v);
                }
                db.SoftwareProducts.Remove(new SoftwareProductEntity { Id = gone.Id });
                merged++;
            }
        }
        // Rows removed and added with the same key in one save: the removals first.
        var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            var added = db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList();
            foreach (var e in added) e.State = EntityState.Detached;
            await db.SaveChangesAsync(ct);
            foreach (var e in added) db.Add(e.Entity);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        finally { if (tx is not null) await tx.DisposeAsync(); }
        return new(merged, left);
    }

    public sealed record MergeResult(int Merged, IReadOnlyList<string> LeftInTopdesk);

    /// <summary>
    /// Removes versions that no device reports and that have no TOPdesk software asset, then products left without
    /// versions. A product that is no longer tracked stays, so the decision is kept. Versions with a TOPdesk asset
    /// stay as well: the software step keeps their status in TOPdesk up to date. Returns the products removed.
    /// </summary>
    public static async Task<int> RemoveUnusedAsync(TopFeedDbContext db, CancellationToken ct)
    {
        await db.SoftwareVersions
            .Where(v => v.TopdeskAssetId == null
                        && !db.DeviceSoftware.Any(s => s.VersionId == v.Id)
                        && !db.ClusterSoftware.Any(s => s.VersionId == v.Id))
            .ExecuteDeleteAsync(ct);
        return await db.SoftwareProducts
            .Where(p => !p.Excluded && !db.SoftwareVersions.Any(v => v.ProductId == p.Id))
            .ExecuteDeleteAsync(ct);
    }
}
