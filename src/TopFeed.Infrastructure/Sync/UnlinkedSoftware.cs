using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Software of devices that are not in TOPdesk yet (unknown devices, for example an approved push agent whose asset
/// is not created yet). Their software goes into the catalog (products and versions) like that of TOPdesk devices, and
/// is listed per unknown device. TOPdesk software assets are still only created for versions a TOPdesk asset has
/// (SoftwarePublisher), because the "installed on" list in TOPdesk can only list TOPdesk assets.
/// </summary>
public static class UnlinkedSoftware
{
    /// <param name="importOff">Integrations whose software import is switched off: a list still stored from them does not count.</param>
    public static async Task<int> RebuildAsync(TopFeedDbContext db, RulesConfig rules, IReadOnlySet<string> importOff, CancellationToken ct)
    {
        // Products and versions created while merging must be stored first: they are looked up by key below.
        await db.SaveChangesAsync(ct);
        db.ReleaseSaved();
        var softwareRules = rules.ToSoftwareRules();
        var mergePolicy = rules.ToMergePolicy();
        var clusterIds = await db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).Select(c => c.Id).ToListAsync(ct);
        var records = clusterIds.Count == 0 ? [] : await db.SourceRecords.AsNoTracking()
            .Where(r => r.ClusterId != null && clusterIds.Contains(r.ClusterId.Value) && r.DeviceId == null && !r.IsDeleted && r.SupersededBy == null)
            .Select(r => new { r.Id, ClusterId = r.ClusterId!.Value, r.IntegrationId, r.NormalizedJson })
            .ToListAsync(ct);
        var software = await SourceRecordJson.SoftwareOfAsync(db, records.Where(r => !importOff.Contains(r.IntegrationId)).Select(r => r.Id).ToList(), ct);

        // The catalog and the stored rows are read without tracking: only what changes is tracked and saved.
        var products = ProductCatalog.Index(await db.SoftwareProducts.AsNoTracking().ToListAsync(ct));
        var versions = ProductCatalog.ByVersion(await db.SoftwareVersions.AsNoTracking().ToListAsync(ct));
        var rows = new Dictionary<(Guid, Guid), ClusterSoftwareEntity>();
        var now = DateTimeOffset.UtcNow;
        foreach (var cluster in records.GroupBy(r => r.ClusterId))
        {
            var parsed = cluster.Select(r => Read(r.NormalizedJson, software.GetValueOrDefault(r.Id))).OfType<Core.Model.SourceRecord>()
                .Where(r => r.Software is not null && (r.Software.IsComplete || r.Software.Items.Count > 0)).ToList();
            if (parsed.Count == 0) continue;
            var freshest = parsed.Select(p => p.LastSeen).Max();
            var inputs = parsed.Select(p => new SoftwareInput(p.Source, p.LastSeen, p.Software!,
                freshest is not null && p.LastSeen is not null && freshest.Value - p.LastSeen.Value > mergePolicy.TimeoutFor(p.Source))).ToList();
            foreach (var i in EffectiveSoftwareCalculator.Calculate(inputs, softwareRules))
            {
                if (!ProductCatalog.TryFind(products, i.Product, out var product))
                {
                    product = new SoftwareProductEntity
                    {
                        Id = Guid.CreateVersion7(), ProductKey = i.Product.Key, DisplayName = i.Product.DisplayName, Publisher = i.Product.Publisher, CreatedAt = now,
                    };
                    db.SoftwareProducts.Add(product);
                    ProductCatalog.Add(products, product);
                }
                else ProductCatalog.Refresh(db, product, i.Product);
                if (product.Excluded) continue;
                var versionKey = (product.Id, SoftwareNormalizer.VersionKey(i.Version));
                if (!versions.TryGetValue(versionKey, out var version))
                {
                    version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = i.Version, CreatedAt = now };
                    db.SoftwareVersions.Add(version);
                    versions[versionKey] = version;
                }
                var known = version.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (i.Sources.Select(s => s.ToString()).Except(known).ToList() is { Count: > 0 } more)
                    db.Tracked(version).SourcesCsv = string.Join(',', known.Concat(more));
                var row = new ClusterSoftwareEntity { ClusterId = cluster.Key, VersionId = version.Id, LastSeenAt = i.LastSeen, InstalledOn = i.InstalledOn };
                (row.Source, row.OtherSources) = InstallSources.Store(i.Sources);
                // Two keys of one product (the agent's MSI code, a name) lead to the same version.
                if (rows.TryGetValue((cluster.Key, version.Id), out var same))
                {
                    (row.Source, row.OtherSources) = InstallSources.Store(InstallSources.Kinds(same.Source, same.OtherSources).Concat(i.Sources));
                    if (row.LastSeenAt is null || same.LastSeenAt > row.LastSeenAt) row.LastSeenAt = same.LastSeenAt;
                    row.InstalledOn = row.Source == i.Source.ToString() ? i.InstalledOn ?? same.InstalledOn : same.InstalledOn ?? i.InstalledOn;
                }
                rows[(cluster.Key, version.Id)] = row;
            }
        }
        // A record that cannot be read is left out, as before.
        static Core.Model.SourceRecord? Read(string normalizedJson, string? softwareJson)
        {
            try { return SourceRecordJson.Read(normalizedJson, softwareJson); }
            catch (System.Text.Json.JsonException) { return null; }
        }

        // Persist the delta together with any new products and versions in one SaveChanges transaction.
        var count = rows.Keys.Select(k => k.Item1).Distinct().Count();
        foreach (var old in await db.ClusterSoftware.AsNoTracking().ToListAsync(ct))
        {
            if (!rows.Remove((old.ClusterId, old.VersionId), out var current))
            {
                db.ClusterSoftware.Remove(old);
                continue;
            }
            if (old.Source == current.Source && old.OtherSources == current.OtherSources && old.LastSeenAt == current.LastSeenAt && old.InstalledOn == current.InstalledOn) continue;
            db.Tracked(old);
            old.Source = current.Source;
            old.OtherSources = current.OtherSources;
            old.LastSeenAt = current.LastSeenAt;
            old.InstalledOn = current.InstalledOn;
        }
        db.ClusterSoftware.AddRange(rows.Values);
        await db.SaveChangesAsync(ct);
        return count;
    }
}
