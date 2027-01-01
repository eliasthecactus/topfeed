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
    /// name ("Microsoft.PowerAutomateDesktop") where a readable name is reported now, or a name in which "®" became an "R"
    /// ("SplashtopR Streamer"). A name only ever gets shorter or readable, so it settles.
    /// </summary>
    public static void Refresh(TopFeedDbContext db, SoftwareProductEntity product, ProductKey reported)
    {
        var stored = product.DisplayName;
        var name = stored != reported.DisplayName && reported.DisplayName.Length > 0
                   && (SoftwareNormalizer.CleanName(stored) != stored
                       || stored.StartsWith(reported.DisplayName + " ", StringComparison.OrdinalIgnoreCase)
                       || IsPackageIdentity(stored) && !IsPackageIdentity(reported.DisplayName)
                       || SoftwareNormalizer.HasGarbledSign(stored) && !SoftwareNormalizer.HasGarbledSign(reported.DisplayName)
                          && SoftwareNormalizer.TitleKey(stored) == SoftwareNormalizer.TitleKey(reported.DisplayName));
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
    /// installer on another. The legal form of the publisher does not count ("TE-SYSTEMS GmbH" and "TE-SYSTEMS"), nor do
    /// trademark signs in the name ("Splashtop® Streamer" and "Splashtop Streamer") or the publisher in front of it
    /// ("VMware Horizon Client" and "Horizon Client", both by VMware).
    /// </summary>
    public static string NameKey(string? publisher, string displayName) => SoftwareNormalizer.NameKey(publisher, displayName);

    /// <summary>The stored products by their key, by <see cref="NameKey"/> and by their name alone (<see cref="SoftwareNormalizer.TitleKeys"/>).</summary>
    public sealed class ProductIndex
    {
        internal Dictionary<string, SoftwareProductEntity> ByKey { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, List<SoftwareProductEntity>> ByTitle { get; } = new(StringComparer.Ordinal);
        public IEnumerable<SoftwareProductEntity> Products => ByTitle.Values.SelectMany(p => p).Distinct();

        internal void AddTitle(SoftwareProductEntity p)
        {
            foreach (var title in SoftwareNormalizer.TitleKeys(p.Publisher, p.DisplayName))
            {
                if (!ByTitle.TryGetValue(title, out var list)) ByTitle[title] = list = [];
                list.Add(p);
            }
        }
    }

    /// <summary>The index of the stored products; a product's own key wins over another one's name.</summary>
    public static ProductIndex Index(IEnumerable<SoftwareProductEntity> products)
    {
        var list = products.ToList();
        var index = new ProductIndex();
        foreach (var p in list) index.ByKey.TryAdd(p.ProductKey, p);
        foreach (var p in list)
        {
            index.ByKey.TryAdd(NameKey(p.Publisher, p.DisplayName), p);
            index.AddTitle(p);
        }
        return index;
    }

    /// <summary>
    /// The stored product for a reported one: by its key, else by its name and publisher. A publisher that is missing on
    /// one side does not speak against the product of that name, as long as only one publisher has one.
    /// </summary>
    public static bool TryFind(ProductIndex index, ProductKey reported, out SoftwareProductEntity product)
    {
        var name = NameKey(reported.Publisher, reported.DisplayName);
        if (index.ByKey.TryGetValue(reported.Key, out product!) || index.ByKey.TryGetValue(name, out product!)) return true;
        var publisher = SoftwareNormalizer.PublisherKey(reported.Publisher);
        foreach (var title in SoftwareNormalizer.TitleKeys(reported.Publisher, reported.DisplayName))
        {
            if (!index.ByTitle.TryGetValue(title, out var named)) continue;
            // The publisher is read now: a product that had none may have got one from a device before (Refresh).
            var publishers = named.Select(p => SoftwareNormalizer.PublisherKey(p.Publisher)).Where(p => p.Length > 0).Distinct().ToList();
            if (publishers.Count > 1 || publishers.Count == 1 && publisher.Length > 0 && publishers[0] != publisher) continue;
            product = named[0];
            // It gets this publisher now: the other spelling of its name leads to it too, in this run already.
            if (publisher.Length > 0) index.ByKey.TryAdd(name, product);
            return true;
        }
        return false;
    }

    /// <summary>Adds a new product to an <see cref="Index"/>.</summary>
    public static void Add(ProductIndex index, SoftwareProductEntity product)
    {
        index.ByKey[product.ProductKey] = product;
        index.ByKey.TryAdd(NameKey(product.Publisher, product.DisplayName), product);
        index.AddTitle(product);
    }

    /// <summary>
    /// Brings the publishers of the stored products in line with the current rules: a publisher name added since, built in
    /// or on the Software catalog page, or a maintainer's address stored by earlier rules. A product known by its MSI or
    /// Store key would keep its old publisher otherwise, and never be merged with the others of its name. A name the rules
    /// give out is final, so rules that build on each other cannot rename a product back and forth. Returns the products changed.
    /// </summary>
    public static async Task<int> ApplyPublisherRulesAsync(TopFeedDbContext db, SoftwareRules rules, CancellationToken ct)
    {
        var final = rules.PublisherAliases.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = 0;
        foreach (var p in await db.SoftwareProducts.AsNoTracking().Where(p => p.Publisher != null).ToListAsync(ct))
        {
            if (final.Contains(p.Publisher!)) continue;
            var publisher = SoftwareNormalizer.CanonicalPublisher(p.Publisher, rules);
            if (publisher == p.Publisher) continue;
            db.Tracked(p).Publisher = publisher;
            changed++;
        }
        if (changed == 0) return 0;
        await db.SaveChangesAsync(ct);
        db.ReleaseSaved();   // the merge that follows removes products by their ID
        return changed;
    }

    /// <summary>
    /// Merges products with the same name and publisher (<see cref="NameKey"/>) into one, and one without a publisher into
    /// the product of its name when only one publisher has one. The one that keeps its ID, name and settings is the one with
    /// TOPdesk software assets, else the oldest. Versions move over; a version both have becomes
    /// one, with the installations of both and the TOPdesk asset of the one that kept it (the other one's asset, if it had
    /// its own, stays in TOPdesk untouched and is listed in <see cref="MergeResult.LeftInTopdesk"/>).
    /// </summary>
    public static async Task<MergeResult> MergeSameNamedAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var products = await db.SoftwareProducts.AsNoTracking().Select(p => new { p.Id, p.Publisher, p.DisplayName, p.CreatedAt }).ToListAsync(ct);
        var byName = products.GroupBy(p => NameKey(p.Publisher, p.DisplayName)).ToDictionary(g => g.Key, g => g.ToList());
        // A name without a publisher belongs to the one publisher that has it, if there is only one.
        var known = products.Where(p => SoftwareNormalizer.PublisherKey(p.Publisher).Length > 0)
            .SelectMany(p => SoftwareNormalizer.TitleKeys(p.Publisher, p.DisplayName).Select(title => (Title: title, Name: NameKey(p.Publisher, p.DisplayName))))
            .Distinct().ToLookup(t => t.Title, t => t.Name);
        foreach (var name in byName.Where(g => SoftwareNormalizer.PublisherKey(g.Value[0].Publisher).Length == 0).Select(g => g.Key).ToList())
        {
            var owners = known[SoftwareNormalizer.TitleKey(byName[name][0].DisplayName)].ToList();
            if (owners.Count == 1 && byName.Remove(name, out var unsigned)) byName[owners[0]].AddRange(unsigned);
        }
        var groups = byName.Values.Where(g => g.Count > 1).ToList();
        if (groups.Count == 0) return new(0, []);

        var ids = groups.SelectMany(g => g.Select(p => p.Id)).ToList();
        var versions = await db.SoftwareVersions.Where(v => ids.Contains(v.ProductId)).ToListAsync(ct);
        var versionIds = versions.Select(v => v.Id).ToList();
        var deviceRows = await db.DeviceSoftware.Where(s => versionIds.Contains(s.VersionId)).ToListAsync(ct);
        var clusterRows = await db.ClusterSoftware.Where(s => versionIds.Contains(s.VersionId)).ToListAsync(ct);
        var left = new List<string>();
        var publishers = new Dictionary<Guid, string>();
        var merged = 0;
        foreach (var g in groups)
        {
            var keep = g.OrderByDescending(p => versions.Any(v => v.ProductId == p.Id && v.TopdeskAssetId != null))
                .ThenBy(p => SoftwareNormalizer.HasGarbledSign(p.DisplayName)).ThenBy(p => p.CreatedAt).ThenBy(p => p.Id).First();
            if (string.IsNullOrWhiteSpace(keep.Publisher) && g.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Publisher)) is { } signed)
                publishers[keep.Id] = signed.Publisher!;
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
                        if (deviceRows.FirstOrDefault(r => r.VersionId == same.Id && r.DeviceId == row.DeviceId) is { } both)
                        {
                            both.InstalledOn ??= row.InstalledOn;
                            (both.Source, both.OtherSources) = InstallSources.Store(InstallSources.Kinds(both.Source, both.OtherSources).Concat(InstallSources.Kinds(row.Source, row.OtherSources)));
                            if (row.FirstReportedAt < both.FirstReportedAt) (both.FirstReportedAt, both.AlreadyThere) = (row.FirstReportedAt, row.AlreadyThere);
                        }
                        else
                        {
                            var moved = new DeviceSoftwareEntity
                            {
                                DeviceId = row.DeviceId, VersionId = same.Id, Source = row.Source, OtherSources = row.OtherSources, LastSeenAt = row.LastSeenAt, MissingSince = row.MissingSince, MissingCount = row.MissingCount,
                                InstalledOn = row.InstalledOn, FirstReportedAt = row.FirstReportedAt, AlreadyThere = row.AlreadyThere,
                            };
                            db.DeviceSoftware.Add(moved);
                            deviceRows.Add(moved);
                        }
                    }
                    foreach (var row in clusterRows.Where(r => r.VersionId == v.Id).ToList())
                    {
                        db.ClusterSoftware.Remove(row);
                        if (!clusterRows.Any(r => r.VersionId == same.Id && r.ClusterId == row.ClusterId))
                        {
                            var moved = new ClusterSoftwareEntity { ClusterId = row.ClusterId, VersionId = same.Id, Source = row.Source, OtherSources = row.OtherSources, LastSeenAt = row.LastSeenAt, InstalledOn = row.InstalledOn };
                            db.ClusterSoftware.Add(moved);
                            clusterRows.Add(moved);
                        }
                    }
                    same.SourcesCsv = string.Join(',', same.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Concat(v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct());
                    if (same.TopdeskAssetId is null && v.TopdeskAssetId is not null) { same.TopdeskAssetId = v.TopdeskAssetId; same.Status = v.Status; same.Adopted = v.Adopted; }
                    else if (v.TopdeskAssetId is not null) left.Add($"{gone.DisplayName} {v.Version} ({v.TopdeskAssetId})");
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
            foreach (var (id, publisher) in publishers)
                await db.SoftwareProducts.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Publisher, publisher), ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        finally { if (tx is not null) await tx.DisposeAsync(); }
        return new(merged, left);
    }

    /// <param name="LeftInTopdesk">Name, version and asset ID of the TOPdesk software assets no version belongs to any more.</param>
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
