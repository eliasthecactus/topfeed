using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record SoftwareStats(int Versions, int Created, int GridsWritten, int MarkedUnused);

/// <summary>
/// One TOPdesk Software asset per product + version, with a data grid of the active devices that have it (spec 11.4).
/// New software is created without alerts.
/// </summary>
public static class SoftwarePublisher
{
    /// <summary>Versions published per round. Tests lower it to prove that the result does not depend on it.</summary>
    internal static int BatchSize { get; set; } = 128;

    /// <summary>Columns that tell the rows of the "installed on" grid apart: the last-seen date updates the row of that device.</summary>
    private static readonly IReadOnlyList<string> SoftwareInstalledOnRowKey = ["device", "source"];

    public static async Task<SoftwareStats> PublishAsync(TopFeedDbContext db, ITopdeskClient client, ActionDispatcher actions,
        TopdeskMappingConfig mapping, RulesConfig rules, string? softwareTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>> integrationsBySource, DateTimeOffset now, CancellationToken ct)
    {
        if (softwareTemplate is null) return new(0, 0, 0, 0);

        // Changes of the stages before (new products and versions among them) are stored first; nothing tracked so far
        // is needed here, and each round below saves and lets go of what it loaded.
        await db.SaveChangesAsync(ct);
        db.ReleaseSaved();
        var products = await db.SoftwareProducts.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var versionIds = await db.SoftwareVersions.OrderBy(v => v.Id).Select(v => v.Id).ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null)
            .Select(d => new { d.Id, d.TopdeskName, d.TopdeskAssetId, d.TopdeskArchived, d.TopdeskStatus, d.IgnoreDynamicSync, d.MergedJson })
            .ToDictionaryAsync(d => d.Id, ct);
        var hosts = devices.Values.ToDictionary(d => d.Id, d =>
            Json.TryRead<Dictionary<string, Core.Merging.MergedField>>(d.MergedJson)?.GetValueOrDefault(Core.Model.FieldKeys.Hostname)?.Value);
        var inUse = rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int created = 0, grids = 0, unused = 0;

        // Bound memory use without keeping a database reader open during TOPdesk writes. Only the versions of a round
        // are tracked, so the save after each created asset does not walk the whole catalog.
        foreach (var ids in versionIds.Chunk(Math.Max(1, BatchSize)))
        {
            var batch = await db.SoftwareVersions.Where(v => ids.Contains(v.Id)).OrderBy(v => v.Id).ToListAsync(ct);
            var installs = await db.DeviceSoftware.AsNoTracking().Where(i => ids.Contains(i.VersionId)).ToListAsync(ct);
            var byVersion = installs.ToLookup(i => i.VersionId);
            // Installations on devices that are not in TOPdesk yet count as a source of the version too.
            var unlinked = (await db.ClusterSoftware.AsNoTracking().Where(i => ids.Contains(i.VersionId))
                .Select(i => new { i.VersionId, i.Source }).Distinct().ToListAsync(ct)).ToLookup(i => i.VersionId, i => i.Source);
            foreach (var version in batch) await PublishVersionAsync(version, byVersion[version.Id].ToList(), unlinked[version.Id]);
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();
        }
        await db.SaveChangesAsync(ct);
        return new SoftwareStats(versionIds.Count, created, grids, unused);

        async Task PublishVersionAsync(SoftwareVersionEntity v, IReadOnlyList<DeviceSoftwareEntity> installed, IEnumerable<string> unlinkedSources)
        {
            var product = products[v.ProductId];
            if (product.Excluded) return;
            // The sources that report this version now, not every source that ever did: a version once seen from a
            // source in dry run would otherwise stay held back for good. While nothing reports it (no installation
            // left), the last known sources stay, so its last writes are held back like the ones before.
            var reporting = installed.Select(i => i.Source).Concat(unlinkedSources).Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (reporting.Count > 0 && !reporting.SequenceEqual(v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)))
                v.SourcesCsv = string.Join(',', reporting);
            var rows = installed
                .Where(i => devices.TryGetValue(i.DeviceId, out var d) && !d.TopdeskArchived && !d.IgnoreDynamicSync
                            && (d.TopdeskStatus is null || inUse.Contains(d.TopdeskStatus)))
                .Select(i =>
                {
                    var d = devices[i.DeviceId];
                    var host = hosts[d.Id];
                    return new SoftwareGridRow(i.DeviceId, d.TopdeskName, host, i.Source, i.LastSeenAt);
                })
                .OrderBy(r => r.TopdeskAssetName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DeviceId)
                .ToList();
            actions.RecordInstalls(v.InstallCount, rows.Count);
            v.InstallCount = rows.Count;
            var name = $"{product.DisplayName} {v.Version}";
            // The integrations whose data this version comes from: a source in dry run holds back its software writes too.
            var causing = v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Concat(rows.Select(r => r.Source)).Distinct()
                .SelectMany(src => integrationsBySource.GetValueOrDefault(src) ?? []).Distinct().ToList();

            if (rows.Count == 0)
            {
                v.EmptySince ??= now;
                if (v.TopdeskAssetId is not null && v.Status != "unused" && now - v.EmptySince >= TimeSpan.FromDays(rules.SoftwareUnusedAfterDays))
                {
                    var assetId = v.TopdeskAssetId;
                    if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetStatus, assetId, $"Set {name} to '{mapping.SoftwareUnusedStatus}'",
                            v.Status, mapping.SoftwareUnusedStatus, $"no installations for {rules.SoftwareUnusedAfterDays} days", CausingIntegrations: causing),
                            () => client.SetStatusAsync(assetId, mapping.SoftwareUnusedStatus, ct), PendingSlot.Software(v.Id, "status"), ct))
                    {
                        v.Status = "unused";
                        unused++;
                    }
                }
                if (v.TopdeskAssetId is null) return;
            }
            else
            {
                v.EmptySince = null;
                if (v.Status == "unused")
                {
                    // Back to the configured status for software in use. Without one the TOPdesk status is left alone.
                    if (v.TopdeskAssetId is { } activeAssetId && !string.IsNullOrWhiteSpace(mapping.SoftwareActiveStatus))
                    {
                        var activeStatus = mapping.SoftwareActiveStatus;
                        if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetStatus, activeAssetId, $"Set {name} to '{activeStatus}'",
                                v.Status, activeStatus, $"{rows.Count} active installation(s)", CausingIntegrations: causing),
                                () => client.SetStatusAsync(activeAssetId, activeStatus, ct), PendingSlot.Software(v.Id, "status"), ct))
                            v.Status = "active";
                    }
                    else v.Status = "active";
                }
            }

            // Untrusted input guard: push-only titles need at least N devices.
            var sourcesList = v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var pushOnly = sourcesList.Length > 0 && sourcesList.All(s => s == "PushAgent");
            if (v.TopdeskAssetId is null && pushOnly && rows.Count < rules.PushOnlySoftwareMinDevices) return;

            if (v.TopdeskAssetId is null)
            {
                var fields = new Dictionary<string, string?>();
                if (!string.IsNullOrWhiteSpace(mapping.SoftwareProductFieldId)) fields[mapping.SoftwareProductFieldId] = Sanitize(product.DisplayName, 200);
                if (!string.IsNullOrWhiteSpace(mapping.SoftwareVersionFieldId)) fields[mapping.SoftwareVersionFieldId] = Sanitize(v.Version, 100);
                if (!string.IsNullOrWhiteSpace(mapping.SoftwarePublisherFieldId)) fields[mapping.SoftwarePublisherFieldId] = Sanitize(product.Publisher, 200);
                string? newId = null;
                if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetCreate, name, $"Create software asset {name}", null,
                        Json.Write(fields), $"{rows.Count} device(s)", CausingIntegrations: causing),
                        async () => newId = await client.CreateAssetAsync(softwareTemplate, Sanitize(name, 250)!, fields, ct), PendingSlot.Software(v.Id, "create"), ct))
                {
                    v.TopdeskAssetId = newId;
                    created++;
                    // Kept at once: if a later step fails, the next run must not create the asset again.
                    await db.SaveChangesAsync(ct);
                }
            }

            // Without a grid field there is no list to write (and nothing to keep pending).
            if (string.IsNullOrWhiteSpace(mapping.SoftwareGridFieldId)) return;
            var hash = SoftwareGridBuilder.Hash(rows) + ":" + mapping.SoftwareGridFieldId;
            if (hash == v.GridHash) return;
            var gridRows = rows.Select(r => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>
            {
                ["device"] = r.TopdeskAssetName, ["hostname"] = r.Hostname, ["source"] = r.Source, ["last_seen"] = r.LastSeen?.ToString("yyyy-MM-dd"),
            }).ToList();
            var target = v.TopdeskAssetId ?? name;
            var gridPlan = new PlannedAction(WriteKind.TopdeskSoftwareGrid, target, $"Grid of {name}: {rows.Count} device(s)", null,
                string.Join(", ", rows.Take(50).Select(r => r.TopdeskAssetName)) + (rows.Count > 50 ? $" … (+{rows.Count - 50})" : ""), "installations changed",
                CausingIntegrations: causing);
            var gridSlot = PendingSlot.Software(v.Id, "grid");
            if (v.TopdeskAssetId is null)
            {
                // Asset was not created yet (dry run or failed): hold the grid as planned/pending, never mark GridHash as written.
                if (actions.IsDry(WriteKind.TopdeskSoftwareGrid, causing))
                    await actions.RunAsync(gridPlan, () => Task.CompletedTask, gridSlot, ct);
                else
                    await actions.HoldAsync(gridPlan, gridSlot);
                return;
            }
            if (await actions.RunAsync(gridPlan,
                    () => client.SetGridAsync(v.TopdeskAssetId, mapping.SoftwareGridFieldId, gridRows, SoftwareInstalledOnRowKey, ct),
                    gridSlot, ct))
            {
                v.GridHash = hash; // only when really written (dry run never marks state as pushed)
                grids++;
            }
        }
    }

    private static string? Sanitize(string? s, int max)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
