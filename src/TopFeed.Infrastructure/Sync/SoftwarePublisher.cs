using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record SoftwareStats(int Versions, int Created, int GridsWritten, int MarkedUnused, int Removed = 0);

/// <summary>A software asset as the list of the run shows it: archived, and whether its removal checkbox is ticked.</summary>
internal sealed record SoftwareAssetState(bool Archived, bool Marked);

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
        var (recreate, inTopdesk) = await ForgetDeletedAssetsAsync(db, client, softwareTemplate, mapping.SoftwareRemovalFieldId, ct);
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
        int created = 0, grids = 0, unused = 0, removed = 0;
        // The longest asset name TOPdesk takes: asked once, when the first asset is created. Without an answer the name is
        // only shortened after TOPdesk refused it as too long, and the length that worked is kept for the rest of the run.
        int? nameMax = null;
        var nameMaxAsked = false;
        var numbering = new AssetIdNumbering(db, client);
        var nameMaxFromTopdesk = false;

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
        return new SoftwareStats(versionIds.Count, created, grids, unused, removed);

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
            if (rules.SoftwareRemoveOnlyMarked && inTopdesk?.GetValueOrDefault(assetId) is not { Marked: true }) return false;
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
                v.Status = "active";
                v.RemovalMarkField = null;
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
                            && (d.TopdeskStatus is null || !outOfUse.Contains(d.TopdeskStatus)))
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

            // An asset TopFeed archived and someone took out of the archive by hand counts as unused again. One archived by
            // hand stays as it is: TopFeed takes out of the archive only what it put there.
            var listed = v.TopdeskAssetId is { } listedId ? inTopdesk?.GetValueOrDefault(listedId) : null;
            if (listed is { Archived: false } && v.Status == "archived") v.Status = "unused";

            if (v.TopdeskAssetId is not null && markField.Length > 0 && v.RemovalMarkField != markField && v.Status != "archived")
                await MarkAsync(v, name, causing);

            if (rows.Count == 0)
            {
                v.EmptySince ??= now;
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
                        v.Status = "active";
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
                string? newId = null;
                if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetCreate, name, $"Create software asset {name}", null,
                        Json.Write(fields), recreate.Contains(v.Id) ? $"{rows.Count} device(s); the asset was deleted in TOPdesk" : $"{rows.Count} device(s)", CausingIntegrations: causing),
                        async () => newId = await CreateAsync(product, v, fields), PendingSlot.Software(v.Id, "create"), ct))
                {
                    v.TopdeskAssetId = newId;
                    v.RemovalMarkField = markField.Length > 0 ? markField : null;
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

    /// <summary>
    /// Versions whose software asset is no longer in TOPdesk (deleted there; an archived asset still counts as there) lose
    /// the link, so the run creates the asset again while devices have the version. All software assets are listed once per
    /// run. When the list cannot be read, or it would unlink most versions at once (a list cut short, another template
    /// chosen), nothing is unlinked.
    /// </summary>
    /// <returns>The versions that were unlinked.</returns>
    internal static async Task<(HashSet<Guid> Gone, Dictionary<string, SoftwareAssetState>? InTopdesk)> ForgetDeletedAssetsAsync(
        TopFeedDbContext db, ITopdeskClient client, string softwareTemplate, string? markField, CancellationToken ct)
    {
        var linked = await db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => new { v.Id, v.TopdeskAssetId }).ToListAsync(ct);
        if (linked.Count == 0) return ([], null);
        var inTopdesk = new Dictionary<string, SoftwareAssetState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await foreach (var a in client.GetAssetsAsync([softwareTemplate], null, ct))
                inTopdesk[a.Id] = new SoftwareAssetState(a.Archived, !string.IsNullOrWhiteSpace(markField) && IsTicked(a.Fields.GetValueOrDefault(markField.Trim())));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ([], null);
        }
        var gone = linked.Where(v => !inTopdesk.ContainsKey(v.TopdeskAssetId!)).Select(v => v.Id).ToHashSet();
        if (gone.Count == 0 || (gone.Count > 10 && gone.Count * 2 > linked.Count)) return ([], inTopdesk);
        await db.SoftwareVersions.Where(v => gone.Contains(v.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(v => v.TopdeskAssetId, (string?)null).SetProperty(v => v.GridHash, (string?)null)
            .SetProperty(v => v.Status, "active").SetProperty(v => v.RemovalMarkField, (string?)null), ct);
        return (gone, inTopdesk);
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

    private static string? Sanitize(string? s, int max)
    {
        if (s is null) return null;
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
