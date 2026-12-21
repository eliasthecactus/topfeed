using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record SoftwareStats(int Versions, int Created, int GridsWritten, int MarkedUnused, int Removed = 0, int Linked = 0, string? LinkCheckError = null,
    int GridsCompared = 0, string? GridCheckError = null, int UnsettledGrids = 0, int Found = 0, int Ambiguous = 0, string? ListError = null);

/// <summary>A software asset as the list of the run shows it: archived, and whether its removal checkbox is ticked.</summary>
internal sealed record SoftwareAssetState(bool Archived, bool Marked);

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

    /// <summary>Software assets whose links are compared with TOPdesk in one run: one request each.</summary>
    private const int LinkChecksPerRun = 200;
    /// <summary>A little under an hour, so a run every hour does not skip every other one.</summary>
    private const int LinkCheckMinutes = 55;

    /// <summary>Columns that tell the rows of the "installed on" grid apart: the last-seen date updates the row of that device.</summary>
    private static readonly IReadOnlyList<string> SoftwareInstalledOnRowKey = ["device", "source"];

    public static async Task<SoftwareStats> PublishAsync(TopFeedDbContext db, ITopdeskClient client, ActionDispatcher actions,
        TopdeskMappingConfig mapping, RulesConfig rules, string? softwareTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>> integrationsBySource, DateTimeOffset now, CancellationToken ct,
        SyncProgress? progress = null)
    {
        if (softwareTemplate is null) return new(0, 0, 0, 0);

        // Changes of the stages before (new products and versions among them) are stored first; nothing tracked so far
        // is needed here, and each round below saves and lets go of what it loaded.
        await db.SaveChangesAsync(ct);
        db.ReleaseSaved();
        var (inTopdesk, recreate, finder, listError) = await ListAssetsAsync(db, client, softwareTemplate, mapping, ct);
        var markField = mapping.SoftwareRemovalFieldId.Trim();
        var products = await db.SoftwareProducts.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var versionIds = await db.SoftwareVersions.OrderBy(v => v.Id).Select(v => v.Id).ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null)
            .Select(d => new { d.Id, d.TopdeskName, d.TopdeskAssetId, d.TopdeskArchived, d.TopdeskStatus, d.IgnoreDynamicSync, d.MergedJson })
            .ToDictionaryAsync(d => d.Id, ct);
        var hosts = devices.Values.ToDictionary(d => d.Id, d =>
            Json.TryRead<Dictionary<string, Core.Merging.MergedField>>(d.MergedJson)?.GetValueOrDefault(Core.Model.FieldKeys.Hostname)?.Value);
        // A device counts unless its status says it is out of use. A status in no list counts too: TOPdesk's own
        // @status (the default status field) only says OPERATIONAL or IMPACTED, which tells nothing about use.
        var outOfUse = rules.InactiveStatuses.Concat(rules.RetiredStatuses).Except(rules.InUseStatuses, StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int created = 0, grids = 0, unused = 0, removed = 0, linked = 0, found = 0, ambiguous = 0;
        // The longest asset name TOPdesk takes: asked once, when the first asset is created. Without an answer the name is
        // only shortened after TOPdesk refused it as too long, and the length that worked is kept for the rest of the run.
        int? nameMax = null;
        var nameMaxAsked = false;
        var numbering = new AssetIdNumbering(db, client);
        var nameMaxFromTopdesk = false;

        // Links can be changed in TOPdesk by hand. Each version is compared about once an hour, the longest unchecked first,
        // and so many in a run that a large catalog is through at least once a day with a run every hour.
        var linkType = mapping.SoftwareLinkTypeId.Trim();
        string? linkCheckError = null, gridCheckError = null;
        int linkCheckErrors = 0, gridCheckErrors = 0, gridsCompared = 0, unsettled = 0;
        HashSet<Guid> linksToCheck = [], gridsToCheck = [];
        if (linkType.Length > 0 && !actions.IsPreview)
        {
            var before = now.AddMinutes(-LinkCheckMinutes);
            linksToCheck = (await db.SoftwareVersions.Where(v => v.LinksHash != null && v.TopdeskAssetId != null && (v.LinksCheckedAt == null || v.LinksCheckedAt <= before))
                .OrderBy(v => v.LinksCheckedAt).Select(v => v.Id).Take(Math.Max(LinkChecksPerRun, versionIds.Count / 24 + 1)).ToListAsync(ct)).ToHashSet();
        }

        // The lists of devices can be changed there too: the same check for them.
        if (!string.IsNullOrWhiteSpace(mapping.SoftwareGridFieldId) && !actions.IsPreview)
            gridsToCheck = (await db.SoftwareVersions.Where(v => v.GridHash != null && v.GridHash != "" && v.TopdeskAssetId != null && v.Status != "archived"
                    && (v.GridCheckAfter == null || v.GridCheckAfter <= now))
                .OrderBy(v => v.GridCheckAfter != null).ThenBy(v => v.GridCheckAfter).ThenBy(v => v.Id).Select(v => v.Id)
                .Take(Math.Max(DeviceProcessor.GridChecksPerRun, versionIds.Count / 24 + 1)).ToListAsync(ct)).ToHashSet();
        progress?.Expect(versionIds.Count);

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
            foreach (var version in batch)
            {
                progress?.Advance();
                await PublishVersionAsync(version, byVersion[version.Id].ToList(), unlinked[version.Id]);
            }
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();
        }
        await db.SaveChangesAsync(ct);
        return new SoftwareStats(versionIds.Count, created, grids, unused, removed, linked, linkCheckError, gridsCompared, gridCheckError, unsettled, found, ambiguous, listError);

        // Ticks the removal checkbox once on an asset TopFeed created before the checkbox was mapped. It is never ticked
        // again: unticked in TOPdesk, it stays unticked.
        async Task MarkAsync(SoftwareVersionEntity v, string name, List<string> causing)
        {
            var assetId = v.TopdeskAssetId!;
            if (inTopdesk?.GetValueOrDefault(assetId) is { Marked: true }) { v.RemovalMarkField = markField; return; }
            if (inTopdesk is null) return; // the list could not be read: whether it is ticked is not known
            if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, assetId, $"Mark {name} as created by TopFeed",
                    null, "true", "TopFeed created this asset; the checkbox allows its removal when no device has it", CausingIntegrations: causing),
                    () => client.UpdateAssetAsync(assetId, new Dictionary<string, string?> { [markField] = "true" }, ct),
                    PendingSlot.Software(v.Id, "mark"), ct))
                v.RemovalMarkField = markField;
        }

        // Archives or deletes the asset of a version no device has had for the configured days. True when it is gone.
        async Task<bool> RemoveIfDueAsync(SoftwareVersionEntity v, string name, List<string> causing)
        {
            if (rules.SoftwareRemoval == SoftwareRemoval.Never || v.TopdeskAssetId is not { } assetId || v.Status == "archived") return false;
            if (inTopdesk?.GetValueOrDefault(assetId) is { Archived: true }) return false; // archived by hand: left alone
            if (now - v.EmptySince < TimeSpan.FromDays(rules.SoftwareRemoveAfterDays)) return false;
            // Only what the list of this run shows as ticked; without the list nothing is removed.
            if ((rules.SoftwareRemoveOnlyMarked || v.Adopted) && inTopdesk?.GetValueOrDefault(assetId) is not { Marked: true }) return false;
            var archive = rules.SoftwareRemoval == SoftwareRemoval.Archive;
            var why = rules.SoftwareRemoveAfterDays == 0 ? "no device has it" : $"no device has had it for {rules.SoftwareRemoveAfterDays} days";
            var plan = new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, assetId, archive ? $"Archive {name}" : $"Delete {name}",
                v.Status, archive ? "archived" : "deleted", why, CausingIntegrations: causing);
            actions.RecordRemoval(plan);
            if (!await actions.RunAsync(plan, archive ? () => client.ArchiveAssetAsync(assetId, rules.SoftwareArchiveReasonId, ct) : () => client.DeleteAssetAsync(assetId, ct),
                    PendingSlot.Software(v.Id, "remove"), ct))
                return false;
            removed++;
            if (archive) v.Status = "archived";
            else
            {
                // Gone from TOPdesk: a device that has the version again brings a new asset.
                v.TopdeskAssetId = null;
                v.GridHash = null;
                v.LinksHash = null;
                v.Status = "active";
                v.RemovalMarkField = null;
                v.Adopted = false;
            }
            return true;
        }

        // Creates the software asset with a name TOPdesk takes. A template that numbers its assets gets no name at all
        // (the client leaves it out), so the name only matters for one without numbering.
        async Task<string> CreateAsync(SoftwareProductEntity product, SoftwareVersionEntity v, Dictionary<string, string?> fields)
        {
            var display = Sanitize(product.DisplayName, 250) ?? "";
            var version = Sanitize(v.Version, 100) ?? "";
            if (!nameMaxAsked)
            {
                nameMaxAsked = true;
                try { nameMax = await client.GetTextFieldMaxLengthAsync("name", ct); }
                catch (TopdeskApiException) { nameMax = null; }
                nameMaxFromTopdesk = nameMax is not null;
            }
            // The admin's own pattern: sent as it is (cut to the length TOPdesk takes), also when the template numbers its
            // assets. With {counter} the number is taken once TOPdesk accepted the Asset-ID.
            string? Value(string key) => key switch
            {
                "product" => display, "version" => version, "publisher" => Sanitize(product.Publisher, 200), _ => null,
            };
            var pattern = mapping.SoftwareAssetIdPattern;
            if (AssetIdPattern.HasCounter(pattern))
            {
                var made = await numbering.CreateAsync(pattern, Value, Math.Min(nameMax ?? 250, 250),
                    n => client.CreateAssetAsync(softwareTemplate, n, fields, ct, keepName: true), ct);
                if (made is not null) return made;
            }
            var own = AssetIdPattern.HasCounter(pattern) ? null : AssetIdPattern.Expand(pattern, Value);
            string NameOf(int max) => own is null ? FitName(display, version, max) : AssetIdPattern.Expand(pattern, Value, null, max) ?? own;
            var name = NameOf(Math.Min(nameMax ?? 250, 250));
            try { return await client.CreateAssetAsync(softwareTemplate, name, fields, ct, keepName: own is not null); }
            // A length TopFeed only learned can still be too long for a longer name: then shorter ones are tried again.
            catch (TopdeskApiException ex) when (NameTooLong(ex) && !nameMaxFromTopdesk)
            {
                var refused = name.Length;
                foreach (var len in NameFallbackLengths.Where(l => l < refused))
                {
                    var shorter = NameOf(len);
                    if (shorter.Length >= refused) continue;
                    try
                    {
                        var id = await client.CreateAssetAsync(softwareTemplate, shorter, fields, ct, keepName: own is not null);
                        nameMax = len;
                        return id;
                    }
                    catch (TopdeskApiException again) when (NameTooLong(again)) { refused = shorter.Length; }
                }
                throw;
            }
        }

        async Task PublishVersionAsync(SoftwareVersionEntity v, IReadOnlyList<DeviceSoftwareEntity> installed, IEnumerable<string> unlinkedSources)
        {
            var product = products[v.ProductId];
            if (product.Excluded)
            {
                // Not tracked: the asset stays, but its links would no longer follow the devices.
                if (v.LinksHash is not null)
                    await WriteLinksAsync(v, $"{product.DisplayName} {v.Version}", [], v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .SelectMany(src => integrationsBySource.GetValueOrDefault(src) ?? []).Distinct().ToList(), "the software is no longer tracked");
                return;
            }
            // The sources that report this version now, not every source that ever did: a version once seen from a
            // source in dry run would otherwise stay held back for good. While nothing reports it (no installation
            // left), the last known sources stay, so its last writes are held back like the ones before.
            var reporting = installed.Select(i => i.Source).Concat(unlinkedSources).Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (reporting.Count > 0 && !reporting.SequenceEqual(v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)))
                v.SourcesCsv = string.Join(',', reporting);
            var rows = installed
                .Where(i => devices.TryGetValue(i.DeviceId, out var d) && !d.TopdeskArchived && !d.IgnoreDynamicSync
                            && (d.TopdeskStatus is null || !outOfUse.Contains(d.TopdeskStatus)))
                .Select(i =>
                {
                    var d = devices[i.DeviceId];
                    var host = hosts[d.Id];
                    return new SoftwareGridRow(i.DeviceId, d.TopdeskName, host, i.Source, i.LastSeenAt, i.MissingSince);
                })
                .OrderBy(r => r.TopdeskAssetName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DeviceId)
                .ToList();
            actions.RecordInstalls(v.InstallCount, rows.Count);
            v.InstallCount = rows.Count;
            var name = $"{product.DisplayName} {v.Version}";
            // The integrations whose data this version comes from: a source in dry run holds back its software writes too.
            var causing = v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Concat(rows.Select(r => r.Source)).Distinct()
                .SelectMany(src => integrationsBySource.GetValueOrDefault(src) ?? []).Distinct().ToList();

            // No asset known for this version: TOPdesk may have one already, made by hand or by TopFeed before a reset. It is
            // used instead of a second one. Nothing is written for that, so it happens in dry run as well.
            string? undecided = null;
            if (v.TopdeskAssetId is null && rows.Count > 0 && finder is not null)
            {
                var same = finder.Find(product.DisplayName, v.Version, product.Publisher);
                if (same.Count == 1)
                {
                    v.TopdeskAssetId = same[0].Id;
                    v.Adopted = true;
                    v.GridHash = null;
                    v.LinksHash = null;
                    // An archived one comes out of the archive below while it is installed.
                    v.Status = inTopdesk?.GetValueOrDefault(same[0].Id) is { Archived: true } ? "archived" : "active";
                    finder.Take(same[0].Id);
                    found++;
                }
                else if (same.Count > 1)
                    undecided = $"TOPdesk has {same.Count} software assets with this product, version and publisher: {string.Join(", ", same.Take(10).Select(a => a.Name))}{(same.Count > 10 ? " …" : "")}. "
                        + "TopFeed does not choose between them and creates no other one. Keep one and delete or archive the others; the next sync run then uses it.";
            }
            else if (v.TopdeskAssetId is null && rows.Count > 0 && listError is not null)
                undecided = "The software assets in TOPdesk could not be listed, so it is not known whether this one exists already. It is tried again in the next run.";

            // The archive as TOPdesk has it. An asset TopFeed archived and someone took out of the archive by hand counts as
            // unused again. One archived by hand counts as archived, whoever archived it: while it is installed it comes out
            // of the archive again below, without installations it stays there and nothing is written to it.
            var listed = v.TopdeskAssetId is { } listedId ? inTopdesk?.GetValueOrDefault(listedId) : null;
            if (listed is { Archived: false } && v.Status == "archived") v.Status = "unused";
            else if (listed is { Archived: true } && v.Status != "archived") v.Status = "archived";

            if (v.TopdeskAssetId is not null && !v.Adopted && markField.Length > 0 && v.RemovalMarkField != markField && v.Status != "archived")
                await MarkAsync(v, name, causing);

            if (rows.Count == 0)
            {
                v.EmptySince ??= now;
                // The links go first: TOPdesk does not delete an asset that is still linked.
                if (v.Status != "archived") await WriteLinksAsync(v, name, rows, causing);
                if (await RemoveIfDueAsync(v, name, causing)) return;
                if (v.Status == "archived") return;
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
                if (v.Status == "archived" && v.TopdeskAssetId is { } archivedId)
                {
                    // Installed again: out of the archive, with the status for software in use when one is set.
                    var back = mapping.SoftwareActiveStatus.Trim();
                    if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, archivedId, $"Take {name} out of the archive",
                            "archived", back.Length > 0 ? back : "status unchanged", $"{rows.Count} active installation(s)", CausingIntegrations: causing),
                            () => client.SetStatusAsync(archivedId, back, ct), PendingSlot.Software(v.Id, "remove"), ct))
                    {
                        v.Status = "active";
                        if (listed is not null) inTopdesk![archivedId] = listed with { Archived = false };
                    }
                    // Still in the archive (dry run, or TOPdesk refused): its device list waits.
                    if (v.Status == "archived") return;
                }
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
                // TopFeed created it, so TopFeed may remove it again: the checkbox says so, and can be unticked in TOPdesk.
                if (markField.Length > 0) fields[markField] = "true";
                var plan = new PlannedAction(WriteKind.TopdeskSoftwareAssetCreate, name, $"Create software asset {name}", null,
                        Json.Write(fields), recreate.Contains(v.Id) ? $"{rows.Count} device(s); the asset was deleted in TOPdesk" : $"{rows.Count} device(s)", CausingIntegrations: causing);
                if (undecided is not null)
                {
                    if (listError is null) ambiguous++;
                    await actions.HoldAsync(plan, PendingSlot.Software(v.Id, "create"), undecided);
                    return;
                }
                string? newId = null;
                if (await actions.RunAsync(plan, async () => newId = await CreateAsync(product, v, fields), PendingSlot.Software(v.Id, "create"), ct))
                {
                    v.TopdeskAssetId = newId;
                    v.Adopted = false;
                    v.RemovalMarkField = markField.Length > 0 ? markField : null;
                    created++;
                    // Kept at once: if a later step fails, the next run must not create the asset again.
                    await db.SaveChangesAsync(ct);
                }
            }

            await WriteGridAsync(v, name, rows, causing);
            if (rows.Count > 0) await WriteLinksAsync(v, name, rows, causing);
        }

        async Task WriteGridAsync(SoftwareVersionEntity v, string name, List<SoftwareGridRow> rows, List<string> causing)
        {
            // Without a grid field there is no list to write (and nothing to keep pending).
            if (string.IsNullOrWhiteSpace(mapping.SoftwareGridFieldId)) return;
            var hash = SoftwareGridBuilder.Hash(rows) + ":" + mapping.SoftwareGridFieldId;
            var reason = "installations changed";
            if (hash == v.GridHash)
            {
                if (await GridDifferenceAsync(v, rows) is not { } difference) return;
                reason = difference;
                v.GridHash = ""; // not as written any more: stays a change until the list is right again
            }
            else if (v.GridHash == "") reason = "the list was changed in TOPdesk";
            var repair = v.GridHash == "";
            var gridRows = rows.Select(r => GridRow(r, withLastSeen: true)).ToList();
            var target = v.TopdeskAssetId ?? name;
            var gridPlan = new PlannedAction(WriteKind.TopdeskSoftwareGrid, target, $"Grid of {name}: {rows.Count} device(s)", null,
                string.Join(", ", rows.Take(50).Select(r => r.TopdeskAssetName + (r.MissingSince is null ? "" : $" ({InstallStatus.Text(r.MissingSince).ToLowerInvariant()})")))
                    + (rows.Count > 50 ? $" … (+{rows.Count - 50})" : ""), reason,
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
                // TOPdesk keeps a value in another form than written: not written again every hour because of that.
                if (repair && await DeviceProcessor.IsUnsettledAsync(client, v.TopdeskAssetId, mapping.SoftwareGridFieldId,
                        rows.Select(r => GridRow(r, withLastSeen: false)).ToList(), SoftwareInstalledOnRowKey, ct))
                {
                    v.GridCheckAfter = now + DeviceProcessor.UnsettledGridInterval;
                    unsettled++;
                }
            }
        }

        static IReadOnlyDictionary<string, string?> GridRow(SoftwareGridRow r, bool withLastSeen)
        {
            var row = new Dictionary<string, string?>
            {
                ["device"] = r.TopdeskAssetName, ["hostname"] = r.Hostname, ["source"] = r.Source, ["status"] = InstallStatus.Text(r.MissingSince),
            };
            if (withLastSeen) row["last_seen"] = r.LastSeen?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return row;
        }

        // What is different in TOPdesk from the list TopFeed wrote (someone changed it there), or null. The last-seen date
        // does not count: it moves every day, and the list is not written for that.
        async Task<string?> GridDifferenceAsync(SoftwareVersionEntity v, List<SoftwareGridRow> rows)
        {
            if (!gridsToCheck.Contains(v.Id) || gridCheckErrors >= DeviceProcessor.MaxGridCheckErrors || v.TopdeskAssetId is not { } assetId
                || inTopdesk?.GetValueOrDefault(assetId) is { Archived: true }) return null;
            v.GridCheckAfter = now + DeviceProcessor.GridCheckInterval; // also after an error: one asset must not block the others
            try
            {
                var difference = await client.CompareGridAsync(assetId, mapping.SoftwareGridFieldId, rows.Select(r => GridRow(r, withLastSeen: false)).ToList(), SoftwareInstalledOnRowKey, ct);
                gridsCompared++;
                return difference.Any ? difference.ToString() : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                gridCheckErrors++;
                gridCheckError ??= ex.Message;
                return null;
            }
        }

        // Links the software asset to the devices of its list, with the link type chosen for this. One call sets them all.
        // Without a link type, or for a product no longer tracked (no rows), the links TopFeed made are removed.
        async Task WriteLinksAsync(SoftwareVersionEntity v, string name, List<SoftwareGridRow> rows, List<string> causing, string reason = "installations changed")
        {
            if (linkType.Length == 0 && v.LinksHash is null) return;
            if (v.TopdeskAssetId is { } known && inTopdesk?.GetValueOrDefault(known) is { Archived: true }) return; // TOPdesk links active assets only
            var targets = linkType.Length == 0 ? [] : rows.Select(r => devices[r.DeviceId].TopdeskAssetId).Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            if (targets.Count == 0 && v.LinksHash is null) return;
            if (linkType.Length == 0) reason = "no link type is chosen";
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', targets))));
            var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var last = v.LinksHash?.Split(':') ?? [];
            var same = last.Length >= 2 && last[0] == linkType && last[1] == hash;
            if (same && last.Length == 2)
            {
                if (!linksToCheck.Contains(v.Id) || linkCheckErrors >= DeviceProcessor.MaxGridCheckErrors || v.TopdeskAssetId is null) return;
                if (await LinkDifferenceAsync(v, targets) is not { } difference) return;
                reason = difference;
                same = false;
                v.LinksHash = linkType + ":"; // not as written any more: stays a change until the links are right again
            }

            var plan = new PlannedAction(WriteKind.TopdeskSoftwareLinks, v.TopdeskAssetId ?? name,
                targets.Count == 0 ? $"Remove the links of {name} to devices" : $"Link {name} to {targets.Count} device(s)", null,
                targets.Count == 0 ? "no links" : string.Join(", ", rows.Select(r => r.TopdeskAssetName).Distinct().Take(50)) + (targets.Count > 50 ? $" … (+{targets.Count - 50})" : ""),
                reason, CausingIntegrations: causing);
            var slot = PendingSlot.Software(v.Id, "links");
            if (v.TopdeskAssetId is not { } assetId)
            {
                // No asset yet (dry run or failed): the links wait with it.
                if (actions.IsDry(WriteKind.TopdeskSoftwareLinks, causing)) await actions.RunAsync(plan, () => Task.CompletedTask, slot, ct);
                else await actions.HoldAsync(plan, slot);
                return;
            }
            // TOPdesk refused some of these devices today: the same list is tried once a day, not in every run.
            if (same && last[2] == today && !actions.IsDry(WriteKind.TopdeskSoftwareLinks, causing))
            {
                await actions.HoldAsync(plan, slot, "TOPdesk refused to link some of these devices today. It is tried again tomorrow, or as soon as the devices change.");
                return;
            }
            IReadOnlyList<string> refused = [];
            var done = await actions.RunAsync(plan, async () =>
            {
                // Another link type was chosen, or none: the links of the one before go.
                if (last.Length >= 2 && last[0] != linkType)
                {
                    try
                    {
                        var kept = await client.SetLinksAsync(assetId, last[0], [], ct);
                        if (kept.Count > 0) throw new InvalidOperationException($"TOPdesk did not remove {kept.Count} of the links.");
                    }
                    catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { } // the link type is gone, and its links with it
                }
                if (linkType.Length == 0) return;
                refused = await client.SetLinksAsync(assetId, linkType, targets, ct);
                if (refused.Count == 0) return;
                var names = rows.GroupBy(r => devices[r.DeviceId].TopdeskAssetId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().TopdeskAssetName, StringComparer.OrdinalIgnoreCase);
                throw new InvalidOperationException($"TOPdesk refused {refused.Count} of the links; the others are set. Refused: "
                    + string.Join(", ", refused.Take(10).Select(id => names.GetValueOrDefault(id) ?? id)) + (refused.Count > 10 ? $" (+{refused.Count - 10})" : "")
                    + ". The template of these assets needs the relationships widget.");
            }, slot, ct);
            if (done) linked++;
            if (!done && refused.Count == 0) return;
            v.LinksCheckedAt = now;
            v.LinksHash = done && targets.Count == 0 ? null : $"{linkType}:{hash}" + (done ? "" : ":" + today);
        }

        // What is different in TOPdesk from the links TopFeed wrote (someone changed them there), or null.
        async Task<string?> LinkDifferenceAsync(SoftwareVersionEntity v, List<string> targets)
        {
            IReadOnlyList<string> there;
            v.LinksCheckedAt = now; // also after an error: one asset that cannot be read must not come first in every run
            try { there = await client.GetLinksAsync(v.TopdeskAssetId!, linkType, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                linkCheckErrors++;
                linkCheckError ??= ex.Message;
                return null;
            }
            var missing = targets.Except(there, StringComparer.OrdinalIgnoreCase).Count();
            var extra = there.Except(targets, StringComparer.OrdinalIgnoreCase).Count();
            return missing + extra == 0 ? null : $"the links were changed in TOPdesk: {missing} missing, {extra} too many";
        }
    }

    /// <summary>
    /// Lists the software assets once per run. Versions whose asset is no longer in TOPdesk (deleted there; an archived
    /// asset still counts as there) lose the link, so the run creates the asset again while devices have the version. When
    /// the list cannot be read, or it would unlink most versions at once (a list cut short, another template chosen),
    /// nothing is unlinked. The assets no version has are kept in the <see cref="SoftwareAssetFinder"/>: a version without an
    /// asset may be one of them.
    /// </summary>
    internal static async Task<SoftwareAssetList> ListAssetsAsync(
        TopFeedDbContext db, ITopdeskClient client, string softwareTemplate, TopdeskMappingConfig mapping, CancellationToken ct)
    {
        if (!await db.SoftwareVersions.AnyAsync(ct)) return new(null, [], null, null);
        var linked = await db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => new { v.Id, v.TopdeskAssetId }).ToListAsync(ct);
        var markField = mapping.SoftwareRemovalFieldId.Trim();
        var inTopdesk = new Dictionary<string, SoftwareAssetState>(StringComparer.OrdinalIgnoreCase);
        var finder = new SoftwareAssetFinder(mapping);
        try
        {
            await foreach (var a in client.GetAssetsAsync([softwareTemplate], null, ct))
            {
                inTopdesk[a.Id] = new SoftwareAssetState(a.Archived, markField.Length > 0 && IsTicked(a.Fields.GetValueOrDefault(markField)));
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
    private static readonly int[] NameFallbackLengths = [100, 80, 64, 50, 40, 32, 24, 20, 16];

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

    private static bool NameTooLong(TopdeskApiException ex) =>
        ex.StatusCode == System.Net.HttpStatusCode.BadRequest && ex.FieldErrors().Any(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase));

    internal static string? Sanitize(string? s, int max)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
