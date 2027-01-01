using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.DryRun;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// One pass of <see cref="SoftwarePublisher"/> over all software versions: what it looked up at the start, what it counted,
/// and the steps for one version. Used once.
/// </summary>
internal sealed class SoftwarePublication(TopFeedDbContext db, ITopdeskClient client, ActionDispatcher actions,
    TopdeskMappingConfig mapping, RulesConfig rules, string softwareTemplate,
    IReadOnlyDictionary<string, IReadOnlyList<string>> integrationsBySource, DateTimeOffset now, SyncProgress? progress, AssetCardSigner? cardKeys, CancellationToken ct)
{
    /// <summary>Software assets whose links are compared with TOPdesk in one run: one request each.</summary>
    private const int LinkChecksPerRun = 200;
    /// <summary>A little under an hour, so a run every hour does not skip every other one.</summary>
    private const int LinkCheckMinutes = 55;

    /// <summary>Columns that tell the rows of the "installed on" grid apart: the last-seen date updates the row of that device.</summary>
    private static readonly IReadOnlyList<string> SoftwareInstalledOnRowKey = ["device", "source"];

    private sealed record PublishedDevice(Guid Id, string TopdeskName, string TopdeskAssetId, bool TopdeskArchived, string? TopdeskStatus, bool IgnoreDynamicSync, string MergedJson);

    // What TOPdesk has, as listed once at the start.
    private Dictionary<string, SoftwareAssetState>? _inTopdesk;
    private HashSet<Guid> _recreate = [];
    private SoftwareAssetFinder? _finder;
    private string? _listError;

    private readonly string _markField = mapping.SoftwareRemovalFieldId.Trim();
    private readonly string _keyField = mapping.SoftwareCardKeyFieldId.Trim();
    // Why TOPdesk refused the first card key of this run: a field the template does not have refuses all of them.
    private string? _keyRefused;
    /// <summary>Asset ID → the card key TopFeed knows to be on it.</summary>
    private Dictionary<string, string?> _keysOnAssets = [];
    private Dictionary<Guid, SoftwareProductEntity> _products = [];
    private Dictionary<Guid, PublishedDevice> _devices = [];
    private Dictionary<Guid, string?> _hosts = [];
    // A device counts unless its status says it is out of use. A status in no list counts too: TOPdesk's own
    // @status (the default status field) only says OPERATIONAL or IMPACTED, which tells nothing about use.
    private readonly HashSet<string> _outOfUse = rules.InactiveStatuses.Concat(rules.RetiredStatuses).Except(rules.InUseStatuses, StringComparer.OrdinalIgnoreCase)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private int _created, _grids, _unused, _removed, _linked, _found, _ambiguous;

    // The longest asset name TOPdesk takes: asked once, when the first asset is created. Without an answer the name is
    // only shortened after TOPdesk refused it as too long, and the length that worked is kept for the rest of the run.
    private int? _nameMax;
    private bool _nameMaxAsked, _nameMaxFromTopdesk;
    private readonly AssetIdNumbering _numbering = new(db, client);

    private readonly string _linkType = mapping.SoftwareLinkTypeId.Trim();
    private HashSet<Guid> _linksToCheck = [], _gridsToCheck = [];
    private string? _linkCheckError, _gridCheckError;
    private int _linkCheckErrors, _gridCheckErrors, _gridsCompared, _unsettled;

    public async Task<SoftwareStats> RunAsync()
    {
        // Changes of the stages before (new products and versions among them) are stored first; nothing tracked so far
        // is needed here, and each round below saves and lets go of what it loaded.
        await db.SaveChangesAsync(ct);
        db.ReleaseSaved();
        (_inTopdesk, _recreate, _finder, _listError) = await SoftwarePublisher.ListAssetsAsync(db, client, softwareTemplate, mapping, rules, ct);
        if (_keyField.Length > 0 && cardKeys is not null)
            _keysOnAssets = await db.PushedState.AsNoTracking().Where(p => p.FieldId == _keyField).ToDictionaryAsync(p => p.TopdeskAssetId, p => p.Value, ct);
        _products = await db.SoftwareProducts.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var versionIds = await db.SoftwareVersions.OrderBy(v => v.Id).Select(v => v.Id).ToListAsync(ct);
        _devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null)
            .Select(d => new PublishedDevice(d.Id, d.TopdeskName, d.TopdeskAssetId, d.TopdeskArchived, d.TopdeskStatus, d.IgnoreDynamicSync, d.MergedJson))
            .ToDictionaryAsync(d => d.Id, ct);
        _hosts = _devices.Values.ToDictionary(d => d.Id, d =>
            Json.TryRead<Dictionary<string, Core.Merging.MergedField>>(d.MergedJson)?.GetValueOrDefault(Core.Model.FieldKeys.Hostname)?.Value);
        if (!actions.IsPreview) await ChooseChecksAsync(versionIds.Count);
        progress?.Expect(versionIds.Count);

        // Bound memory use without keeping a database reader open during TOPdesk writes. Only the versions of a round
        // are tracked, so the save after each created asset does not walk the whole catalog.
        foreach (var ids in versionIds.Chunk(Math.Max(1, SoftwarePublisher.BatchSize)))
        {
            var batch = await db.SoftwareVersions.Where(v => ids.Contains(v.Id)).OrderBy(v => v.Id).ToListAsync(ct);
            var installs = await db.DeviceSoftware.AsNoTracking().Where(i => ids.Contains(i.VersionId)).ToListAsync(ct);
            var byVersion = installs.ToLookup(i => i.VersionId);
            // Installations on devices that are not in TOPdesk yet count as a source of the version too.
            var unlinked = (await db.ClusterSoftware.AsNoTracking().Where(i => ids.Contains(i.VersionId))
                .Select(i => new { i.VersionId, i.Source, i.OtherSources }).Distinct().ToListAsync(ct)).ToLookup(i => i.VersionId, i => InstallSources.All(i.Source, i.OtherSources));
            foreach (var version in batch)
            {
                progress?.Advance();
                await PublishVersionAsync(version, byVersion[version.Id].ToList(), unlinked[version.Id].SelectMany(s => s));
            }
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();
        }
        await db.SaveChangesAsync(ct);
        return new SoftwareStats(versionIds.Count, _created, _grids, _unused, _removed, _linked, _linkCheckError, _gridsCompared, _gridCheckError, _unsettled, _found, _ambiguous, _listError);
    }

    /// <summary>
    /// Links and device lists can be changed in TOPdesk by hand. Each version is compared about once an hour, the longest
    /// unchecked first, and so many in a run that a large catalog is through at least once a day with a run every hour.
    /// </summary>
    private async Task ChooseChecksAsync(int versions)
    {
        if (_linkType.Length > 0)
        {
            var before = now.AddMinutes(-LinkCheckMinutes);
            _linksToCheck = (await db.SoftwareVersions.Where(v => v.LinksHash != null && v.TopdeskAssetId != null && (v.LinksCheckedAt == null || v.LinksCheckedAt <= before))
                .OrderBy(v => v.LinksCheckedAt).Select(v => v.Id).Take(Math.Max(LinkChecksPerRun, versions / 24 + 1)).ToListAsync(ct)).ToHashSet();
        }
        if (!string.IsNullOrWhiteSpace(mapping.SoftwareGridFieldId))
            _gridsToCheck = (await db.SoftwareVersions.Where(v => v.GridHash != null && v.GridHash != "" && v.TopdeskAssetId != null && v.Status != "archived"
                    && (v.GridCheckAfter == null || v.GridCheckAfter <= now))
                .OrderBy(v => v.GridCheckAfter != null).ThenBy(v => v.GridCheckAfter).ThenBy(v => v.Id).Select(v => v.Id)
                .Take(Math.Max(DeviceProcessor.GridChecksPerRun, versions / 24 + 1)).ToListAsync(ct)).ToHashSet();
    }

    // ---------- one version ----------

    private async Task PublishVersionAsync(SoftwareVersionEntity v, IReadOnlyList<DeviceSoftwareEntity> installed, IEnumerable<string> unlinkedSources)
    {
        var product = _products[v.ProductId];
        var name = $"{product.DisplayName} {v.Version}";
        if (product.Excluded)
        {
            // Not tracked: the asset stays, but its links would no longer follow the devices.
            if (v.LinksHash is not null) await WriteLinksAsync(v, name, [], IntegrationsOf(SourcesOf(v)), "the software is no longer tracked");
            return;
        }
        KeepReportingSources(v, installed, unlinkedSources);
        var rows = GridRows(installed);
        actions.RecordInstalls(v.InstallCount, rows.Count);
        v.InstallCount = rows.Count;
        // The integrations whose data this version comes from: a source in dry run holds back its software writes too.
        var causing = IntegrationsOf(SourcesOf(v).Concat(rows.Select(r => r.Source)));

        var undecided = UseAssetInTopdesk(v, product, rows.Count);
        var listed = FollowArchive(v);
        if (v.TopdeskAssetId is not null && !v.Adopted && _markField.Length > 0 && v.RemovalMarkField != _markField && v.Status != "archived")
            await MarkAsync(v, name, causing);

        var goOn = rows.Count == 0 ? await WithoutInstallationsAsync(v, name, causing) : await WithInstallationsAsync(v, name, rows.Count, causing, listed);
        if (!goOn) return;

        if (v.TopdeskAssetId is null)
        {
            // Untrusted input guard: push-only titles need at least N devices.
            var sources = SourcesOf(v);
            if (sources.Length > 0 && sources.All(s => s == "PushAgent") && rows.Count < rules.PushOnlySoftwareMinDevices) return;
            if (!await CreateMissingAsync(v, product, name, rows.Count, causing, undecided)) return;
        }

        await WriteCardKeyAsync(v, name, causing);
        await WriteGridAsync(v, name, rows, causing);
        if (rows.Count > 0) await WriteLinksAsync(v, name, rows, causing);
    }

    private static string[] SourcesOf(SoftwareVersionEntity v) => v.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private List<string> IntegrationsOf(IEnumerable<string> sources) =>
        sources.Distinct().SelectMany(src => integrationsBySource.GetValueOrDefault(src) ?? []).Distinct().ToList();

    /// <summary>
    /// The sources that report this version now, not every source that ever did: a version once seen from a source in dry
    /// run would otherwise stay held back for good. While nothing reports it (no installation left), the last known
    /// sources stay, so its last writes are held back like the ones before.
    /// </summary>
    private static void KeepReportingSources(SoftwareVersionEntity v, IReadOnlyList<DeviceSoftwareEntity> installed, IEnumerable<string> unlinkedSources)
    {
        var reporting = installed.SelectMany(i => InstallSources.All(i.Source, i.OtherSources)).Concat(unlinkedSources)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (reporting.Count > 0 && !reporting.SequenceEqual(SourcesOf(v).Order(StringComparer.Ordinal)))
            v.SourcesCsv = string.Join(',', reporting);
    }

    /// <summary>The devices that count for the list of a version, in the order they are written.</summary>
    private List<SoftwareGridRow> GridRows(IReadOnlyList<DeviceSoftwareEntity> installed) => installed
        .Where(i => _devices.TryGetValue(i.DeviceId, out var d) && !d.TopdeskArchived && !d.IgnoreDynamicSync
                    && (d.TopdeskStatus is null || !_outOfUse.Contains(d.TopdeskStatus)))
        .Select(i => new SoftwareGridRow(i.DeviceId, _devices[i.DeviceId].TopdeskName, _hosts[i.DeviceId], i.Source, i.LastSeenAt, i.MissingSince))
        .OrderBy(r => r.TopdeskAssetName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DeviceId)
        .ToList();

    /// <summary>
    /// No asset known for this version: TOPdesk may have one already, made by hand or by TopFeed before a reset. It is used
    /// instead of a second one. Nothing is written for that, so it happens in dry run as well.
    /// </summary>
    /// <returns>Why no asset may be created now, or null.</returns>
    private string? UseAssetInTopdesk(SoftwareVersionEntity v, SoftwareProductEntity product, int devices)
    {
        if (v.TopdeskAssetId is not null || devices == 0) return null;
        if (_finder is null)
            return _listError is null ? null
                : "The software assets in TOPdesk could not be listed, so it is not known whether this one exists already. It is tried again in the next run.";
        var same = _finder.Find(product.DisplayName, v.Version, product.Publisher);
        if (same.Count > 1)
            return $"TOPdesk has {same.Count} software assets with this product, version and publisher: {string.Join(", ", same.Take(10).Select(a => a.Name))}{(same.Count > 10 ? " …" : "")}. "
                + "TopFeed does not choose between them and creates no other one. Keep one and delete or archive the others; the next sync run then uses it.";
        if (same.Count == 0) return null;
        v.TopdeskAssetId = same[0].Id;
        v.Adopted = true;
        v.GridHash = null;
        v.LinksHash = null;
        // An archived one comes out of the archive later in this pass while it is installed.
        v.Status = _inTopdesk?.GetValueOrDefault(same[0].Id) is { Archived: true } ? "archived" : "active";
        _finder.Take(same[0].Id);
        _found++;
        return null;
    }

    /// <summary>
    /// The archive as TOPdesk has it. An asset TopFeed archived and someone took out of the archive by hand counts as unused
    /// again. One archived by hand counts as archived, whoever archived it: while it is installed it comes out of the
    /// archive again, without installations it stays there and nothing is written to it.
    /// </summary>
    private SoftwareAssetState? FollowArchive(SoftwareVersionEntity v)
    {
        var listed = v.TopdeskAssetId is { } id ? _inTopdesk?.GetValueOrDefault(id) : null;
        if (listed is { Archived: false } && v.Status == "archived") v.Status = "unused";
        else if (listed is { Archived: true } && v.Status != "archived") v.Status = "archived";
        return listed;
    }

    /// <summary>No device has the version: its links go, then the asset is removed or marked as unused when that is due.</summary>
    /// <returns>Whether its (empty) list is still to be written.</returns>
    private async Task<bool> WithoutInstallationsAsync(SoftwareVersionEntity v, string name, List<string> causing)
    {
        v.EmptySince ??= now;
        // The links go first: TOPdesk does not delete an asset that is still linked.
        if (v.Status != "archived") await WriteLinksAsync(v, name, [], causing);
        if (await RemoveIfDueAsync(v, name, causing)) return false;
        if (v.Status == "archived") return false;
        if (v.TopdeskAssetId is not { } assetId) return false;
        if (v.Status != "unused" && now - v.EmptySince >= TimeSpan.FromDays(rules.SoftwareUnusedAfterDays)
            && await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetStatus, assetId, $"Set {name} to '{mapping.SoftwareUnusedStatus}'",
                    v.Status, mapping.SoftwareUnusedStatus, $"no installations for {rules.SoftwareUnusedAfterDays} days", CausingIntegrations: causing),
                () => client.SetStatusAsync(assetId, mapping.SoftwareUnusedStatus, ct), PendingSlot.Software(v.Id, "status"), ct))
        {
            v.Status = "unused";
            _unused++;
        }
        return true;
    }

    /// <summary>Devices have the version: an asset in the archive comes out of it, one marked as unused is in use again.</summary>
    /// <returns>Whether its list can be written: not while it is still in the archive.</returns>
    private async Task<bool> WithInstallationsAsync(SoftwareVersionEntity v, string name, int devices, List<string> causing, SoftwareAssetState? listed)
    {
        v.EmptySince = null;
        if (v.Status == "archived" && v.TopdeskAssetId is { } archivedId)
        {
            // Installed again: out of the archive, with the status for software in use when one is set.
            var back = mapping.SoftwareActiveStatus.Trim();
            if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, archivedId, $"Take {name} out of the archive",
                    "archived", back.Length > 0 ? back : "status unchanged", $"{devices} active installation(s)", CausingIntegrations: causing),
                    () => client.SetStatusAsync(archivedId, back, ct), PendingSlot.Software(v.Id, "remove"), ct))
            {
                v.Status = "active";
                if (listed is not null) _inTopdesk![archivedId] = listed with { Archived = false };
            }
            // Still in the archive (dry run, or TOPdesk refused): its device list waits.
            if (v.Status == "archived") return false;
        }
        if (v.Status != "unused") return true;
        // Back to the configured status for software in use. Without one the TOPdesk status is left alone.
        if (v.TopdeskAssetId is { } activeAssetId && !string.IsNullOrWhiteSpace(mapping.SoftwareActiveStatus))
        {
            var activeStatus = mapping.SoftwareActiveStatus;
            if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetStatus, activeAssetId, $"Set {name} to '{activeStatus}'",
                    v.Status, activeStatus, $"{devices} active installation(s)", CausingIntegrations: causing),
                    () => client.SetStatusAsync(activeAssetId, activeStatus, ct), PendingSlot.Software(v.Id, "status"), ct))
                v.Status = "active";
        }
        else v.Status = "active";
        return true;
    }

    /// <summary>Creates the asset of a version that has none, unless <paramref name="undecided"/> says why not.</summary>
    /// <returns>False when the creation waits for a decision; true also in dry run, where the list is planned with it.</returns>
    private async Task<bool> CreateMissingAsync(SoftwareVersionEntity v, SoftwareProductEntity product, string name, int devices, List<string> causing, string? undecided)
    {
        var fields = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(mapping.SoftwareProductFieldId)) fields[mapping.SoftwareProductFieldId] = SoftwarePublisher.Sanitize(product.DisplayName, 200);
        if (!string.IsNullOrWhiteSpace(mapping.SoftwareVersionFieldId)) fields[mapping.SoftwareVersionFieldId] = SoftwarePublisher.Sanitize(v.Version, 100);
        if (!string.IsNullOrWhiteSpace(mapping.SoftwarePublisherFieldId)) fields[mapping.SoftwarePublisherFieldId] = SoftwarePublisher.Sanitize(product.Publisher, 200);
        // TopFeed created it, so TopFeed may remove it again: the checkbox says so, and can be unticked in TOPdesk.
        if (_markField.Length > 0) fields[_markField] = "true";
        var plan = new PlannedAction(WriteKind.TopdeskSoftwareAssetCreate, name, $"Create software asset {name}", null,
            Json.Write(fields), _recreate.Contains(v.Id) ? $"{devices} device(s); the asset was deleted in TOPdesk" : $"{devices} device(s)", CausingIntegrations: causing);
        if (undecided is not null)
        {
            if (_listError is null) _ambiguous++;
            await actions.HoldAsync(plan, PendingSlot.Software(v.Id, "create"), undecided);
            return false;
        }
        string? newId = null;
        if (await actions.RunAsync(plan, async () => newId = await CreateAsync(product, v, fields), PendingSlot.Software(v.Id, "create"), ct))
        {
            v.TopdeskAssetId = newId;
            v.Adopted = false;
            v.RemovalMarkField = _markField.Length > 0 ? _markField : null;
            _created++;
            // Kept at once: if a later step fails, the next run must not create the asset again.
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    // ---------- writes ----------

    // Ticks the removal checkbox once on an asset TopFeed created before the checkbox was mapped. It is never ticked
    // again: unticked in TOPdesk, it stays unticked.
    private async Task MarkAsync(SoftwareVersionEntity v, string name, List<string> causing)
    {
        var assetId = v.TopdeskAssetId!;
        if (_inTopdesk?.GetValueOrDefault(assetId) is { Marked: true }) { v.RemovalMarkField = _markField; return; }
        if (_inTopdesk is null) return; // the list could not be read: whether it is ticked is not known
        if (await actions.RunAsync(new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, assetId, $"Mark {name} as created by TopFeed",
                null, "true", "TopFeed created this asset; the checkbox allows its removal when no device has it", CausingIntegrations: causing),
                () => client.UpdateAssetAsync(assetId, new Dictionary<string, string?> { [_markField] = "true" }, ct),
                PendingSlot.Software(v.Id, "mark"), ct))
            v.RemovalMarkField = _markField;
    }

    // The key of the asset's card in TOPdesk. An asset created in this run is not in the list yet: it gets its key in the
    // next one. What TOPdesk has decides, so a key someone changed or emptied there is written again; only where the list
    // leaves the field out does the key written last count, or every run would write it once more.
    private async Task WriteCardKeyAsync(SoftwareVersionEntity v, string name, List<string> causing)
    {
        if (_keyField.Length == 0 || v.TopdeskAssetId is not { } assetId || cardKeys?.KeyFor(assetId) is not { } key) return;
        if (_inTopdesk?.GetValueOrDefault(assetId) is not { Archived: false } listed) return;
        var known = _keysOnAssets.TryGetValue(assetId, out var last);
        if (listed.CardKeyListed ? listed.CardKey?.Trim() == key : last == key)
        {
            if (!known || last != key) RememberCardKey(assetId, key, known);
            return;
        }
        var plan = new PlannedAction(WriteKind.TopdeskFieldUpdate, assetId, $"Update {name}: {AssetCardKeys.FieldKey}",
            Json.Write(new Dictionary<string, string?> { [_keyField] = listed.CardKey }), Json.Write(new Dictionary<string, string?> { [_keyField] = key }),
            "key of the TopFeed card of this asset", CausingIntegrations: causing);
        var slot = PendingSlot.Software(v.Id, "cardkey");
        if (_keyRefused is not null && !actions.IsDry(plan.Kind, causing))
        {
            await actions.HoldAsync(plan, slot, "Not tried in this run: TOPdesk refused the card key of another software asset. " + _keyRefused);
            return;
        }
        if (!await actions.RunAsync(plan, async () =>
            {
                try { await client.UpdateAssetAsync(assetId, new Dictionary<string, string?> { [_keyField] = key }, ct); }
                catch (TopdeskApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden) { _keyRefused = ex.Message; throw; }
            }, slot, ct))
            return;
        RememberCardKey(assetId, key, known);
    }

    private void RememberCardKey(string assetId, string key, bool known)
    {
        var state = new TopdeskPushedStateEntity { TopdeskAssetId = assetId, FieldId = _keyField, Value = key, PushedAt = now };
        if (known) db.PushedState.Update(state); else db.PushedState.Add(state);
        _keysOnAssets[assetId] = key;
    }

    // Archives or deletes the asset of a version no device has had for the configured days. True when it is gone.
    private async Task<bool> RemoveIfDueAsync(SoftwareVersionEntity v, string name, List<string> causing)
    {
        if (rules.SoftwareRemoval == SoftwareRemoval.Never || v.TopdeskAssetId is not { } assetId || v.Status == "archived") return false;
        if (_inTopdesk?.GetValueOrDefault(assetId) is { Archived: true }) return false; // archived by hand: left alone
        if (now - v.EmptySince < TimeSpan.FromDays(rules.SoftwareRemoveAfterDays)) return false;
        // Only what the list of this run shows as ticked; without the list nothing is removed.
        if ((rules.SoftwareRemoveOnlyMarked || v.Adopted) && _inTopdesk?.GetValueOrDefault(assetId) is not { Marked: true }) return false;
        var archive = rules.SoftwareRemoval == SoftwareRemoval.Archive;
        var why = rules.SoftwareRemoveAfterDays == 0 ? "no device has it" : $"no device has had it for {rules.SoftwareRemoveAfterDays} days";
        var plan = new PlannedAction(WriteKind.TopdeskSoftwareAssetRemove, assetId, archive ? $"Archive {name}" : $"Delete {name}",
            v.Status, archive ? "archived" : "deleted", why, CausingIntegrations: causing);
        actions.RecordRemoval(plan);
        if (!await actions.RunAsync(plan, archive ? () => client.ArchiveAssetAsync(assetId, rules.SoftwareArchiveReasonId, ct) : () => client.DeleteAssetAsync(assetId, ct),
                PendingSlot.Software(v.Id, "remove"), ct))
            return false;
        _removed++;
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
    private async Task<string> CreateAsync(SoftwareProductEntity product, SoftwareVersionEntity v, Dictionary<string, string?> fields)
    {
        var display = SoftwarePublisher.Sanitize(product.DisplayName, 250) ?? "";
        var version = SoftwarePublisher.Sanitize(v.Version, 100) ?? "";
        if (!_nameMaxAsked)
        {
            _nameMaxAsked = true;
            try { _nameMax = await client.GetTextFieldMaxLengthAsync("name", ct); }
            catch (TopdeskApiException) { _nameMax = null; }
            _nameMaxFromTopdesk = _nameMax is not null;
        }
        // The admin's own pattern: sent as it is (cut to the length TOPdesk takes), also when the template numbers its
        // assets. With {counter} the number is taken once TOPdesk accepted the Asset-ID.
        string? Value(string key) => key switch
        {
            "product" => display, "version" => version, "publisher" => SoftwarePublisher.Sanitize(product.Publisher, 200), _ => null,
        };
        var pattern = mapping.SoftwareAssetIdPattern;
        if (AssetIdPattern.HasCounter(pattern))
        {
            var made = await _numbering.CreateAsync(pattern, Value, Math.Min(_nameMax ?? 250, 250),
                n => client.CreateAssetAsync(softwareTemplate, n, fields, ct, keepName: true), ct);
            if (made is not null) return made;
        }
        var own = AssetIdPattern.HasCounter(pattern) ? null : AssetIdPattern.Expand(pattern, Value);
        string NameOf(int max) => own is null ? SoftwarePublisher.FitName(display, version, max) : AssetIdPattern.Expand(pattern, Value, null, max) ?? own;
        var name = NameOf(Math.Min(_nameMax ?? 250, 250));
        try { return await client.CreateAssetAsync(softwareTemplate, name, fields, ct, keepName: own is not null); }
        // A length TopFeed only learned can still be too long for a longer name: then shorter ones are tried again.
        catch (TopdeskApiException ex) when (SoftwarePublisher.NameTooLong(ex) && !_nameMaxFromTopdesk)
        {
            var refused = name.Length;
            foreach (var len in SoftwarePublisher.NameFallbackLengths.Where(l => l < refused))
            {
                var shorter = NameOf(len);
                if (shorter.Length >= refused) continue;
                try
                {
                    var id = await client.CreateAssetAsync(softwareTemplate, shorter, fields, ct, keepName: own is not null);
                    _nameMax = len;
                    return id;
                }
                catch (TopdeskApiException again) when (SoftwarePublisher.NameTooLong(again)) { refused = shorter.Length; }
            }
            throw;
        }
    }

    private async Task WriteGridAsync(SoftwareVersionEntity v, string name, List<SoftwareGridRow> rows, List<string> causing)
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
        var gridPlan = new PlannedAction(WriteKind.TopdeskSoftwareGrid, target, $"Grid of {name}: {rows.Count} device(s)", v.GridHash is null ? null : GridChange.NotRead,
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
        if (await actions.RunListAsync(gridPlan,
                () => client.SetGridAsync(v.TopdeskAssetId, mapping.SoftwareGridFieldId, gridRows, SoftwareInstalledOnRowKey, ct),
                SoftwareInstalledOnRowKey, gridSlot, ct))
        {
            v.GridHash = hash; // only when really written (dry run never marks state as pushed)
            _grids++;
            // TOPdesk keeps a value in another form than written: not written again every hour because of that.
            if (repair && await DeviceProcessor.IsUnsettledAsync(client, v.TopdeskAssetId, mapping.SoftwareGridFieldId,
                    rows.Select(r => GridRow(r, withLastSeen: false)).ToList(), SoftwareInstalledOnRowKey, ct))
            {
                v.GridCheckAfter = now + DeviceProcessor.UnsettledGridInterval;
                _unsettled++;
            }
        }
    }

    private static IReadOnlyDictionary<string, string?> GridRow(SoftwareGridRow r, bool withLastSeen)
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
    private async Task<string?> GridDifferenceAsync(SoftwareVersionEntity v, List<SoftwareGridRow> rows)
    {
        if (!_gridsToCheck.Contains(v.Id) || _gridCheckErrors >= DeviceProcessor.MaxGridCheckErrors || v.TopdeskAssetId is not { } assetId
            || _inTopdesk?.GetValueOrDefault(assetId) is { Archived: true }) return null;
        v.GridCheckAfter = now + DeviceProcessor.GridCheckInterval; // also after an error: one asset must not block the others
        try
        {
            var difference = await client.CompareGridAsync(assetId, mapping.SoftwareGridFieldId, rows.Select(r => GridRow(r, withLastSeen: false)).ToList(), SoftwareInstalledOnRowKey, ct);
            _gridsCompared++;
            return difference.Any ? difference.ToString() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _gridCheckErrors++;
            _gridCheckError ??= ex.Message;
            return null;
        }
    }

    // Links the software asset to the devices of its list, with the link type chosen for this. One call sets them all.
    // Without a link type, or for a product no longer tracked (no rows), the links TopFeed made are removed.
    private async Task WriteLinksAsync(SoftwareVersionEntity v, string name, List<SoftwareGridRow> rows, List<string> causing, string reason = "installations changed")
    {
        if (_linkType.Length == 0 && v.LinksHash is null) return;
        if (v.TopdeskAssetId is { } known && _inTopdesk?.GetValueOrDefault(known) is { Archived: true }) return; // TOPdesk links active assets only
        var targets = _linkType.Length == 0 ? [] : rows.Select(r => _devices[r.DeviceId].TopdeskAssetId).Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        if (targets.Count == 0 && v.LinksHash is null) return;
        if (_linkType.Length == 0) reason = "no link type is chosen";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', targets))));
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var last = v.LinksHash?.Split(':') ?? [];
        var same = last.Length >= 2 && last[0] == _linkType && last[1] == hash;
        if (same && last.Length == 2)
        {
            if (!_linksToCheck.Contains(v.Id) || _linkCheckErrors >= DeviceProcessor.MaxGridCheckErrors || v.TopdeskAssetId is null) return;
            if (await LinkDifferenceAsync(v, targets) is not { } difference) return;
            reason = difference;
            same = false;
            v.LinksHash = _linkType + ":"; // not as written any more: stays a change until the links are right again
        }

        var plan = new PlannedAction(WriteKind.TopdeskSoftwareLinks, v.TopdeskAssetId ?? name,
            targets.Count == 0 ? $"Remove the links of {name} to devices" : $"Link {name} to {targets.Count} device(s)", v.LinksHash is null ? null : "(not read: TopFeed sets all links at once)",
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
            if (last.Length >= 2 && last[0] != _linkType)
            {
                try
                {
                    var kept = await client.SetLinksAsync(assetId, last[0], [], ct);
                    if (kept.Count > 0) throw new InvalidOperationException($"TOPdesk did not remove {kept.Count} of the links.");
                }
                catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { } // the link type is gone, and its links with it
            }
            if (_linkType.Length == 0) return;
            refused = await client.SetLinksAsync(assetId, _linkType, targets, ct);
            if (refused.Count == 0) return;
            var names = rows.GroupBy(r => _devices[r.DeviceId].TopdeskAssetId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().TopdeskAssetName, StringComparer.OrdinalIgnoreCase);
            throw new InvalidOperationException($"TOPdesk refused {refused.Count} of the links; the others are set. Refused: "
                + string.Join(", ", refused.Take(10).Select(id => names.GetValueOrDefault(id) ?? id)) + (refused.Count > 10 ? $" (+{refused.Count - 10})" : "")
                + ". The template of these assets needs the relationships widget.");
        }, slot, ct);
        if (done) _linked++;
        if (!done && refused.Count == 0) return;
        v.LinksCheckedAt = now;
        v.LinksHash = done && targets.Count == 0 ? null : $"{_linkType}:{hash}" + (done ? "" : ":" + today);
    }

    // What is different in TOPdesk from the links TopFeed wrote (someone changed them there), or null.
    private async Task<string?> LinkDifferenceAsync(SoftwareVersionEntity v, List<string> targets)
    {
        IReadOnlyList<string> there;
        v.LinksCheckedAt = now; // also after an error: one asset that cannot be read must not come first in every run
        try { there = await client.GetLinksAsync(v.TopdeskAssetId!, _linkType, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _linkCheckErrors++;
            _linkCheckError ??= ex.Message;
            return null;
        }
        var missing = targets.Except(there, StringComparer.OrdinalIgnoreCase).Count();
        var extra = there.Except(targets, StringComparer.OrdinalIgnoreCase).Count();
        return missing + extra == 0 ? null : $"the links were changed in TOPdesk: {missing} missing, {extra} too many";
    }
}
