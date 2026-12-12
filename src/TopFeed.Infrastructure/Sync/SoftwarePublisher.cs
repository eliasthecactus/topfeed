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
    public static async Task<SoftwareStats> PublishAsync(TopFeedDbContext db, ITopdeskClient client, ActionDispatcher actions,
        TopdeskMappingConfig mapping, RulesConfig rules, string? softwareTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>> integrationsBySource, DateTimeOffset now, CancellationToken ct)
    {
        if (softwareTemplate is null) return new(0, 0, 0, 0);

        var products = await db.SoftwareProducts.ToDictionaryAsync(p => p.Id, ct);
        var versions = await db.SoftwareVersions.ToListAsync(ct);
        var installs = await db.DeviceSoftware.AsNoTracking().ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking()
            .Select(d => new { d.Id, d.TopdeskName, d.TopdeskAssetId, d.TopdeskArchived, d.TopdeskStatus, d.IgnoreDynamicSync, d.MergedJson })
            .ToDictionaryAsync(d => d.Id, ct);
        var inUse = rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byVersion = installs.GroupBy(i => i.VersionId).ToDictionary(g => g.Key, g => g.ToList());
        int created = 0, grids = 0, unused = 0;

        foreach (var v in versions)
        {
            var product = products[v.ProductId];
            if (product.Excluded) continue;
            var rows = (byVersion.GetValueOrDefault(v.Id) ?? [])
                .Where(i => devices.TryGetValue(i.DeviceId, out var d) && !d.TopdeskArchived && !d.IgnoreDynamicSync
                            && (d.TopdeskStatus is null || inUse.Contains(d.TopdeskStatus)))
                .Select(i =>
                {
                    var d = devices[i.DeviceId];
                    var host = Json.TryRead<Dictionary<string, Core.Merging.MergedField>>(d.MergedJson)?.GetValueOrDefault(Core.Model.FieldKeys.Hostname)?.Value;
                    return new SoftwareGridRow(i.DeviceId, d.TopdeskName, host, i.Source, i.LastSeenAt);
                })
                .OrderBy(r => r.TopdeskAssetName, StringComparer.OrdinalIgnoreCase)
                .ToList();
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
                            () => client.SetStatusAsync(assetId, mapping.SoftwareUnusedStatus, ct), PendingSlot.Software(v.Id, "status")))
                    {
                        v.Status = "unused";
                        unused++;
                    }
                }
                if (v.TopdeskAssetId is null) continue;
            }
            else
            {
                v.EmptySince = null;
                if (v.Status == "unused") v.Status = "active";
            }

            // Untrusted input guard: push-only titles need at least N devices.
            var pushOnly = v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).All(s => s == "PushAgent");
            if (v.TopdeskAssetId is null && pushOnly && rows.Count < rules.PushOnlySoftwareMinDevices) continue;

            if (v.TopdeskAssetId is null)
            {
                var fields = new Dictionary<string, string?>
                {
                    [mapping.SoftwareProductFieldId] = Sanitize(product.DisplayName, 200),
                    [mapping.SoftwareVersionFieldId] = Sanitize(v.Version, 100),
                    [mapping.SoftwarePublisherFieldId] = Sanitize(product.Publisher, 200),
                };
                string? newId = null;
                if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetCreate, name, $"Create software asset {name}", null,
                        Json.Write(fields), $"{rows.Count} device(s)", CausingIntegrations: causing),
                        async () => newId = await client.CreateAssetAsync(softwareTemplate, Sanitize(name, 250)!, fields, ct), PendingSlot.Software(v.Id, "create")))
                {
                    v.TopdeskAssetId = newId;
                    created++;
                }
            }

            var hash = SoftwareGridBuilder.Hash(rows);
            if (hash == v.GridHash) continue;
            var gridRows = rows.Select(r => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>
            {
                ["device"] = r.TopdeskAssetName, ["hostname"] = r.Hostname, ["source"] = r.Source, ["last_seen"] = r.LastSeen?.ToString("yyyy-MM-dd"),
            }).ToList();
            var target = v.TopdeskAssetId ?? name;
            if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareGrid, target, $"Grid of {name}: {rows.Count} device(s)", null,
                    string.Join(", ", rows.Take(50).Select(r => r.TopdeskAssetName)) + (rows.Count > 50 ? $" … (+{rows.Count - 50})" : ""), "installations changed",
                    CausingIntegrations: causing),
                    () => v.TopdeskAssetId is null ? Task.CompletedTask : client.SetGridAsync(v.TopdeskAssetId, mapping.SoftwareGridFieldId, gridRows, ct),
                    PendingSlot.Software(v.Id, "grid")))
            {
                v.GridHash = hash; // only when really written (dry run never marks state as pushed)
                grids++;
            }
        }
        await db.SaveChangesAsync(ct);
        return new SoftwareStats(versions.Count, created, grids, unused);
    }

    private static string? Sanitize(string? s, int max)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
