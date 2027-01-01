using TopFeed.Core.Classification;
using TopFeed.Core.Dns;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Core.Relations;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sync;

public sealed record TopdeskReadStats(int Assets, int New, int Changed, int? Delta = null, int Absent = 0);

/// <summary>
/// The serial number of a TOPdesk asset in the form it is looked up by (<see cref="DeviceEntity.TopdeskSerial"/>), so
/// the preview of a waiting agent finds the asset through an index instead of reading the fields of every asset.
/// <para>
/// Taken as the matcher takes it (MatchingService.BuildIndexFrom): the serial field of the device's own template,
/// the name of the option instead of its ID for a dropdown field, then upper case with letters and digits only.
/// Blocklists are not applied: they are settings, and the value an agent sends is checked against them before
/// the lookup.
/// </para>
/// </summary>
internal static class TopdeskSerial
{
    /// <summary>Setting that says which mapping the stored values were computed with.</summary>
    public const string BasisKey = "topdesk_serial_basis";
    public sealed record Basis(string Hash);

    public static string Normalize(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "" : new string(raw.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <param name="optionName">Name of a dropdown option by field ID and option ID, null when it is none.</param>
    public static string Of(TopdeskMappingConfig mapping, string? templateKey,
        IReadOnlyDictionary<string, string?> fields, Func<string, string, string?> optionName)
    {
        var fieldId = mapping.FieldId(templateKey, FieldKeys.Serial);
        var value = fields.GetValueOrDefault(fieldId);
        return Normalize(value is not null && optionName(fieldId, value.Trim()) is { } name ? name : value);
    }

    /// <summary>
    /// What the stored values depend on besides the asset: the serial field of every template, and of the fallback
    /// template for assets of an unknown template. While the mapping differs from the one of the last full read, the
    /// stored values are not used.
    /// </summary>
    public static string BasisOf(TopdeskMappingConfig mapping) => WriteReview.Hash(Json.Write(new
    {
        Templates = mapping.HardwareTemplates.Select(t => $"{t.Key}|{mapping.FieldId(t.Key, FieldKeys.Serial)}"),
        Fallback = mapping.FieldId(null, FieldKeys.Serial),
    }));
}

/// <summary>Reads hardware assets from TOPdesk; devices exist only as counterparts of TOPdesk assets (spec 3.1).</summary>
public static class TopdeskReader
{
    private sealed record ReadCursor(string Scope, DateTimeOffset Full, DateTimeOffset Last);
    public const string CursorKey = "topdesk_read_cursor";

    /// <summary>
    /// Makes the next read a full one. For what a single asset cannot tell: it is gone, or it moved to another
    /// template (which may or may not be mapped). Only the full read reconciles scope and templates.
    /// </summary>
    internal static async Task RequestFullReadAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var state = await db.Settings.SingleOrDefaultAsync(s => s.Key == CursorKey, ct);
        if (state != null) db.Settings.Remove(state);
    }

    /// <summary>
    /// Brings the stored copy of an asset in line with the asset as it was just fetched on its own (the check before a
    /// write), the way <see cref="ReadAsync"/> stores an asset of the list. With incremental reads an asset that
    /// differs from its stored copy without a newer modification date would otherwise stay stale until the next full
    /// read. The template stays as it is (see <see cref="RequestFullReadAsync"/>). The name and an empty status are
    /// left alone: the single-asset response is not the list's, and neither decides whether TopFeed may write.
    /// </summary>
    /// <summary>
    /// The same status, also when it was stored as the option ID of a dropdown (as before 0.12.20) and now comes as the
    /// option name: switching to the name is no status change, which would restart the alerts that wait for one.
    /// </summary>
    internal static bool SameStatus(string? stored, TopdeskAsset a) =>
        stored == a.Status || (a.StatusOptionId is { } id && string.Equals(stored, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Stores the status; a status TopFeed wrote, kept as the option ID, becomes its name too.</summary>
    internal static void SetStatus(DeviceEntity d, TopdeskAsset a)
    {
        if (a.StatusOptionId is { } id && a.Status is { } name && string.Equals(d.StatusSetByTopFeed, id, StringComparison.OrdinalIgnoreCase))
            d.StatusSetByTopFeed = name;
        d.TopdeskStatus = a.Status;
    }

    internal static void Refresh(DeviceEntity d, TopdeskAsset a, TopdeskMappingConfig mapping, DateTimeOffset now)
    {
        var status = a.Status ?? d.TopdeskStatus;
        if (!SameStatus(d.TopdeskStatus, a with { Status = status }) || d.TopdeskArchived != a.Archived) d.TopdeskStatusChangedAt = now;
        SetStatus(d, a with { Status = status });
        d.TopdeskArchived = a.Archived;
        d.TopdeskFieldsJson = Json.Write(a.Fields);
        d.TopdeskSerial = TopdeskSerial.Of(mapping, d.TemplateKey, a.Fields, (field, value) => OwnOption(a, field, value));
        d.IgnoreDynamicSync = IsTrue(a.Fields.GetValueOrDefault(mapping.IgnoreFieldId));
        d.SuppressAlertsUntil = LocalTime.ParseDate(a.Fields.GetValueOrDefault(mapping.SuppressAlertsFieldId));
        d.TopdeskReadAt = now;
        d.UpdatedAt = now;
    }

    /// <summary>The name of the option an asset has in a dropdown field, as TOPdesk returned it with the asset.</summary>
    private static string? OwnOption(TopdeskAsset a, string field, string value) =>
        a.Options.TryGetValue(field, out var o) && string.Equals(o.Id, value, StringComparison.OrdinalIgnoreCase) ? o.Name : null;

    /// <summary>jsonb does not keep key order or whitespace, so compare content, not strings.</summary>
    private static bool SameFields(string? storedJson, IReadOnlyDictionary<string, string?> current)
    {
        if (storedJson is null) return false;
        var stored = Json.Read<Dictionary<string, string?>>(storedJson);
        return stored.Count == current.Count && current.All(kv => stored.TryGetValue(kv.Key, out var v) && v == kv.Value);
    }

    public static async Task<(TopdeskReadStats Stats, string? SoftwareTemplateId)> ReadAsync(
        TopFeedDbContext db, ITopdeskClient client, TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct,
        string? incrementalTarget = null, bool scheduled = false, int absentPercent = 20, ILogger? log = null, SyncProgress? progress = null)
    {
        var templates = await client.GetTemplatesAsync(ct);
        TopdeskTemplate? Resolve(string? reference) => string.IsNullOrWhiteSpace(reference) ? null
            : templates.FirstOrDefault(x => x.Id == reference) ?? templates.FirstOrDefault(x => string.Equals(x.Name, reference, StringComparison.OrdinalIgnoreCase));
        // TOPdesk template ID → mapping template. Two mapping templates on the same TOPdesk template: the first wins.
        var hardware = new Dictionary<string, AssetTemplate>();
        foreach (var t in mapping.HardwareTemplates)
            if (Resolve(t.Reference) is { } td) hardware.TryAdd(td.Id, t);
        var softwareId = Resolve(mapping.SoftwareTemplate)?.Id;

        // Overlap by five minutes for paging and clock skew. Only a full inventory proves absence.
        var state = await db.Settings.SingleOrDefaultAsync(s => s.Key == CursorKey, ct);
        var cursor = Json.TryRead<ReadCursor>(state?.ValueJson);
        var scope = incrementalTarget == null ? null : WriteReview.Hash(
            Json.Write(new { incrementalTarget, mapping, templates = hardware.Keys.Order(StringComparer.Ordinal) }));
        DateTimeOffset? since = scheduled && scope != null && cursor?.Scope == scope &&
            cursor.Last <= now && now - cursor.Full < TimeSpan.FromDays(1) ? cursor.Last.AddMinutes(-5) : null;
        Dictionary<string, DeviceEntity> existing;
        var delta = new List<TopdeskAsset>();
        if (since != null)
        {
            await foreach (var asset in client.GetAssetsAsync(hardware.Keys, since, ct)) delta.Add(asset);
            var ids = delta.Select(a => a.Id).ToArray();
            existing = await db.Devices.Where(d => ids.Contains(d.TopdeskAssetId)).ToDictionaryAsync(d => d.TopdeskAssetId, ct);
        }
        else existing = await db.Devices.ToDictionaryAsync(d => d.TopdeskAssetId, ct);

        // Dropdown options from the template definitions and from the values on the assets.
        var options = new Dictionary<(string Field, string Id), string>();
        foreach (var f in templates.Where(t => hardware.ContainsKey(t.Id)).SelectMany(t => t.Fields))
            foreach (var (oid, oname) in f.Options) options.TryAdd((f.Id, oid), oname);
        // And straight from TOPdesk for the mapped fields: a dropdown takes an option ID, and an option that no asset has
        // yet is neither in the template nor in the values, so the value would go out as text and TOPdesk refuse it.
        foreach (var fieldId in DropdownCandidates(mapping, templates.Where(t => hardware.ContainsKey(t.Id)).ToList()))
        {
            IReadOnlyList<(string Id, string Name)>? list;
            try { list = await client.GetDropdownOptionsAsync(fieldId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log?.LogWarning("The options of the dropdown field {Field} could not be read from TOPdesk: {Error}", fieldId, ex.Message);
                continue;
            }
            foreach (var (oid, oname) in list ?? []) options[(fieldId, oid)] = oname;
        }
        int count = 0, created = 0, changed = 0;
        // The first read of a template brings assets that were there long before.
        var readBefore = (await db.Devices.Where(d => d.TopdeskTemplateId != null).Select(d => d.TopdeskTemplateId!).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var absent = since == null ? existing.Values.Where(d => d.TopdeskReadAt != null).Select(d => d.TopdeskAssetId).ToHashSet() : [];
        // Assets whose template is still mapped are expected in a full read; the others left the scope with their template.
        bool Mapped(DeviceEntity d) => d.TopdeskTemplateId is { } t && hardware.ContainsKey(t);
        var expected = since == null ? existing.Values.Count(d => d.TopdeskReadAt != null && Mapped(d)) : 0;
        var seenAssets = new List<Guid>();
        var restored = new List<Guid>();
        if (since == null)
        {
            progress?.Expect(expected, approximate: true);
            await foreach (var asset in client.GetAssetsAsync(hardware.Keys, null, ct)) { progress?.Advance(); ReadAsset(asset); }
            if (count == 0 && absent.Count > 0)
                throw new InvalidOperationException("Empty TOPdesk inventory after a nonempty read. Check the hardware templates and account permissions.");
        }
        else foreach (var asset in delta) ReadAsset(asset);
        // Assets deleted in TOPdesk although their template is still read. A few are normal; a large share points to a
        // read that returned only part of the inventory (permissions, paging), which must not hide the rest.
        var deleted = absent.Where(id => Mapped(existing[id])).ToList();
        if (deleted.Count >= 10 && deleted.Count * 100L > absentPercent * (long)expected)
            throw new InvalidOperationException(
                $"TOPdesk returned {expected - deleted.Count} of {expected} known assets of the mapped templates. Check the account permissions. " +
                "If the assets were really deleted, raise Safety:AbsentPercent for one run.");

        void ReadAsset(TopdeskAsset a)
        {
            if (!hardware.ContainsKey(a.TemplateId)) return;
            absent.Remove(a.Id);
            count++;
            foreach (var (field, opt) in a.Options) options.TryAdd((field, opt.Id), opt.Name);
            var isNew = !existing.TryGetValue(a.Id, out var d);
            var assetChanged = false;
            if (isNew)
            {
                d = new DeviceEntity { Id = Guid.CreateVersion7(), TopdeskAssetId = a.Id, CreatedAt = now, AlreadyThere = !readBefore.Contains(a.TemplateId), Dirty = true, DirtyReason = "new TOPdesk asset" };
                db.Devices.Add(d);
                existing[a.Id] = d;
                created++;
            }
            else if (d!.TopdeskReadAt == null || !SameFields(d.TopdeskFieldsJson, a.Fields) || d.TopdeskStatus != a.Status || d.TopdeskArchived != a.Archived || d.TopdeskName != a.Name)
            {
                d.Dirty = true;
                if (d.TopdeskReadAt == null) restored.Add(d.Id);
                d.DirtyReason = "TOPdesk asset changed";
                if (!SameStatus(d.TopdeskStatus, a) || d.TopdeskArchived != a.Archived) d.TopdeskStatusChangedAt = now;
                changed++;
                assetChanged = true;
            }
            var template = hardware.GetValueOrDefault(a.TemplateId);
            var templateChanged = d!.TemplateKey != template?.Key || d.TopdeskTemplateId != a.TemplateId;
            if (templateChanged)
            {
                d.Dirty = true;
                d.DirtyReason ??= "template changed";
            }
            var ignore = IsTrue(a.Fields.GetValueOrDefault(mapping.IgnoreFieldId));
            var suppressUntil = LocalTime.ParseDate(a.Fields.GetValueOrDefault(mapping.SuppressAlertsFieldId));
            if (isNew || assetChanged || templateChanged || d.IgnoreDynamicSync != ignore || d.SuppressAlertsUntil != suppressUntil)
            {
                d.TopdeskName = a.Name;
                d.TopdeskTemplateId = a.TemplateId;
                d.TemplateKey = template?.Key;
                SetStatus(d, a);
                d.TopdeskArchived = a.Archived;
                d.TopdeskFieldsJson = Json.Write(a.Fields);
                d.IgnoreDynamicSync = ignore;
                d.SuppressAlertsUntil = suppressUntil;
                d.TopdeskReadAt = now;
                d.UpdatedAt = now;
            }
            else
            {
                seenAssets.Add(d.Id);
            }
            // Kept for every asset that is read, changed or not: the value also depends on the mapping, and devices
            // stored by an earlier version have none yet.
            var serial = TopdeskSerial.Of(mapping, template?.Key, a.Fields,
                (field, value) => OwnOption(a, field, value) ?? options.GetValueOrDefault((field, value)));
            if (d.TopdeskSerial != serial) d.TopdeskSerial = serial;
        }
        // An asset of a mapped template that the read did not return is only taken as deleted when TOPdesk says so for
        // that asset. Moved to a template that is not mapped, it left the scope like the assets of a template taken
        // off the mapping page: it keeps its records, MAC addresses and software. Still there in a mapped template,
        // the read was incomplete (below the guard above): nothing of it is touched in this run. The same when the
        // question cannot be answered. The guard bounds how many assets are asked for.
        foreach (var id in deleted.ToList())
        {
            TopdeskAsset? asset;
            try { asset = await client.GetAssetAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log?.LogWarning(ex, "TOPdesk asset {Asset} was not in the read and could not be checked; it is left as it is in this run", id);
                deleted.Remove(id);
                absent.Remove(id);
                continue;
            }
            if (asset == null) continue;
            deleted.Remove(id);
            if (hardware.ContainsKey(asset.TemplateId))
            {
                log?.LogWarning("TOPdesk asset {Asset} was not in the read but exists; it is left as it is in this run", id);
                absent.Remove(id);
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (scope != null)
        {
            if (state == null) db.Settings.Add(state = new SettingEntity { Key = CursorKey });
            state.ValueJson = Json.Write(new ReadCursor(scope, since == null ? now : cursor!.Full, now));
            state.UpdatedAt = now;
        }
        else if (state != null) db.Settings.Remove(state);
        if (since == null)
        {
            // Every asset in scope was read with this mapping: the stored serial numbers are current for it.
            var basis = await db.Settings.SingleOrDefaultAsync(s => s.Key == TopdeskSerial.BasisKey, ct);
            var hash = Json.Write(new TopdeskSerial.Basis(TopdeskSerial.BasisOf(mapping)));
            if (basis == null) db.Settings.Add(new SettingEntity { Key = TopdeskSerial.BasisKey, ValueJson = hash, UpdatedAt = now });
            else if (Json.TryRead<TopdeskSerial.Basis>(basis.ValueJson) != Json.Read<TopdeskSerial.Basis>(hash)) { basis.ValueJson = hash; basis.UpdatedAt = now; }
        }
        foreach (var id in absent)
        {
            var missing = existing[id];
            missing.TopdeskReadAt = null;
            missing.Dirty = false;
            missing.DirtyReason = "Outside current TOPdesk inventory";
        }
        if (absent.Count > 0)
        {
            var removed = absent.Select(id => existing[id].Id).ToList();
            await db.PendingChanges.Where(p => p.DeviceId != null && removed.Contains(p.DeviceId.Value)).ExecuteDeleteAsync(ct);
        }
        if (deleted.Count > 0)
        {
            // The asset is gone, not only out of scope: its records are free again, so a machine that still reports
            // shows up as an unknown device instead of staying linked to a device nobody sees.
            var gone = deleted.Select(id => existing[id].Id).ToList();
            // Soft-deleted records too: one that comes back later must not come back linked to a device nobody sees.
            await db.SourceRecords.Where(r => r.DeviceId != null && gone.Contains(r.DeviceId.Value))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.DeviceId, (Guid?)null)
                    .SetProperty(r => r.MatchOutcome, "Unmatched")
                    .SetProperty(r => r.MatchMethod, (string?)null)
                    .SetProperty(r => r.MatchConfidence, (int?)null)
                    .SetProperty(r => r.MatchReason, "TOPdesk asset deleted")
                    .SetProperty(r => r.ManualIdentityHash, (string?)null)
                    .SetProperty(r => r.SupersededBy, (Guid?)null)
                    .SetProperty(r => r.IsWeakLink, false)
                    .SetProperty(r => r.NeedsRevalidation, false)
                    .SetProperty(r => r.HardwareChanged, false)
                    .SetProperty(r => r.NeedsMatch, r => !r.IsDeleted), ct);
            // Nothing of the device is left either. Its MAC addresses in particular: an asset created again for the
            // same machine is a new device, and its own onboard MAC would count as shared with the deleted one.
            // Devices that only left the scope with their template keep all of this: they come back with their links.
            await db.MacEntries.Where(m => gone.Contains(m.DeviceId)).ExecuteDeleteAsync(ct);
            await db.DeviceSoftware.Where(s => gone.Contains(s.DeviceId)).ExecuteDeleteAsync(ct);
            await db.Relations.Where(r => gone.Contains(r.ChildDeviceId)).ExecuteDeleteAsync(ct);
            // TOPdesk removed the links of the deleted asset with it: its virtual machines are linked to no host now.
            await db.Relations.Where(r => r.ParentDeviceId != null && gone.Contains(r.ParentDeviceId.Value))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.ParentDeviceId, (Guid?)null)
                    .SetProperty(r => r.LinkedParentTopdeskId, (string?)null), ct);
        }
        var optionsChanged = await SaveOptionsAsync(db, options, now, ct);
        await db.SaveChangesAsync(ct);
        // A value that could not be written (no dropdown option for it) may fit now: TOPdesk has a new option, or the
        // mapping page translates it. Such devices are merged again in this run, so the note and its alert go away.
        if (optionsChanged || cursor?.Scope != scope)
            await DeviceDirty.MarkAsync(db, db.Devices.Where(d => d.WriteNotesJson != null && !d.Dirty),
                d => d.WriteNotesJson != null && !d.Dirty, "dropdown options or mapping changed", ct);
        if (seenAssets.Count > 0)
            await db.Devices.Where(d => seenAssets.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskReadAt, now), ct);

        // New assets may match previously unlinked records. A corrected asset can also settle an open decision between two
        // assets (one serial number on both), whether the record kept its link or has none. Assets that went away:
        // MatchingService looks at the decisions that name them.
        if (created > 0 || changed > 0)
            await db.SourceRecords.Where(r => !r.IsDeleted && (r.DeviceId == null || r.MatchOutcome == nameof(MatchOutcome.Conflict)))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        if (restored.Count > 0)
            await db.SourceRecords.Where(r => r.DeviceId != null && restored.Contains(r.DeviceId.Value) && !r.IsDeleted)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        await tx.CommitAsync(ct);
        var total = since == null ? count : await db.Devices.CountAsync(d => d.TopdeskReadAt != null, ct);
        return (new TopdeskReadStats(total, created, changed, since == null ? null : count, absent.Count), softwareId);
    }

    /// <summary>
    /// The mapped TOPdesk fields that may be dropdowns: every field a hardware template maps, unless the template
    /// definitions say it is of another type (text, number, date, checkbox, grid).
    /// </summary>
    internal static IReadOnlyList<string> DropdownCandidates(TopdeskMappingConfig mapping, IReadOnlyList<TopdeskTemplate> templates)
    {
        var definitions = templates.SelectMany(t => t.Fields).GroupBy(f => f.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return mapping.HardwareTemplates.SelectMany(t => t.Fields)
            .SelectMany(m => m.TopdeskFieldId.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(id => !id.StartsWith('@'))
            .Distinct(StringComparer.Ordinal)
            .Where(id => !definitions.TryGetValue(id, out var defs) || defs.Any(MayBeDropdown))
            .ToList();

        static bool MayBeDropdown(TopdeskTemplateField f)
        {
            if (f.Options.Count > 0 || string.IsNullOrWhiteSpace(f.Type)) return true;
            var t = f.Type.ToLowerInvariant();
            if (t.Contains("drop") || t.Contains("select") || t.Contains("option") || t.Contains("choice")) return true;
            string[] other = ["text", "memo", "number", "numeric", "integer", "decimal", "date", "time", "bool", "checkbox", "grid", "idlist", "assetidlist", "url", "email"];
            return !other.Any(t.Contains);
        }
    }

    /// <summary>
    /// Adds new options and renames changed ones; options no longer seen are kept (they may still be valid).
    /// Returns whether an option was added or renamed.
    /// </summary>
    private static async Task<bool> SaveOptionsAsync(TopFeedDbContext db, Dictionary<(string Field, string Id), string> seen, DateTimeOffset now, CancellationToken ct)
    {
        if (seen.Count == 0) return false;
        var stored = await db.TopdeskOptions.ToDictionaryAsync(o => (o.FieldId, o.OptionId), ct);
        var changed = false;
        foreach (var ((field, id), name) in seen)
        {
            if (field.Length > 200 || id.Length > 200) continue;
            var clean = name.Length > 500 ? name[..500] : name;
            if (!stored.TryGetValue((field, id), out var o))
            {
                db.TopdeskOptions.Add(stored[(field, id)] = new TopdeskOptionEntity { FieldId = field, OptionId = id, Name = clean, SeenAt = now });
                changed = true;
            }
            else if (o.Name != clean) { o.Name = clean; o.SeenAt = now; changed = true; }
        }
        return changed;
    }

    /// <summary>Known options per TOPdesk field ID.</summary>
    public static async Task<Dictionary<string, List<(string Id, string Name)>>> OptionsAsync(TopFeedDbContext db, CancellationToken ct) =>
        (await db.TopdeskOptions.AsNoTracking().ToListAsync(ct))
            .GroupBy(o => o.FieldId).ToDictionary(g => g.Key, g => g.Select(o => (o.OptionId, o.Name)).ToList());

    public static bool IsTrue(string? v) => v is not null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1"
        || v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v.Equals("ja", StringComparison.OrdinalIgnoreCase));
}

public sealed record ProcessContext(
    ITopdeskClient Topdesk,
    ActionDispatcher Actions,
    TopdeskMappingConfig Mapping,
    RulesConfig Rules,
    /// <summary>Integrations whose last successful read is overdue: staleness of their records is frozen.</summary>
    IReadOnlySet<string> IntegrationsInOutage,
    DateTimeOffset Now)
{
    /// <summary>Where the run says how far it is; null for the simulation.</summary>
    public SyncProgress? Progress { get; init; }

    /// <summary>Name and base URL per integration ID, for the sources grid.</summary>
    public IReadOnlyDictionary<string, (string Name, string? BaseUrl)> Integrations { get; init; } = new Dictionary<string, (string, string?)>();

    /// <summary>Integrations that could import software and have that switched off: what they reported before does not stay.</summary>
    public IReadOnlySet<string> SoftwareImportOff { get; init; } = new HashSet<string>();

    /// <summary>Known options of TOPdesk dropdown fields, per field ID.</summary>
    public IReadOnlyDictionary<string, List<(string Id, string Name)>> DropdownOptions { get; init; } = new Dictionary<string, List<(string, string)>>();

    /// <summary>Makes the card keys that go into <see cref="TopdeskMappingConfig.CardKeyFieldId"/>; null while the card in TOPdesk is off.</summary>
    public AssetCardSigner? CardKeys { get; init; }

    /// <summary>The warranties looked up at Lenovo, by normalized serial number, and when.</summary>
    public IReadOnlyDictionary<string, (Warranty Warranty, DateTimeOffset At)> Warranties { get; init; } = new Dictionary<string, (Warranty, DateTimeOffset)>();

    /// <summary>The integrations that read DNS names (<see cref="DnsNames.ReadBy"/>).</summary>
    public IReadOnlyList<string> DnsReadBy { get; init; } = [];

    /// <summary>What was different in TOPdesk, for the grids <see cref="DeviceProcessor.CheckGridsAsync"/> found changed in this run.</summary>
    internal Dictionary<(Guid DeviceId, string FieldId), string> GridDifferences { get; } = [];
    /// <summary>Grids TOPdesk still shows with other values right after they were written.</summary>
    internal List<string> UnsettledGrids { get; } = [];
}

/// <param name="Compared">Grids compared with TOPdesk.</param>
/// <param name="Changed">Grids that differed; their devices are merged again in this run.</param>
/// <param name="Error">Why grids could not be compared, or null.</param>
public sealed record GridCheckStats(int Compared, int Changed, string? Error);

/// <summary>Merges dirty devices and reconciles their fields, software and hypervisor relation with TOPdesk.</summary>
public sealed class DeviceProcessor
{
    /// <summary>
    /// Devices merged per round: each round loads its devices with their records, pushed state, relation and
    /// installations, saves and lets go of them, so memory and the cost of each save do not grow with the fleet.
    /// Tests lower it to prove that the result does not depend on where a round ends.
    /// </summary>
    internal static int ChunkSize { get; set; } = 250;

    public async Task<int> ProcessDirtyAsync(TopFeedDbContext db, ProcessContext ctx, CancellationToken ct)
    {
        // The devices to merge are fixed here: one that stays marked (identity review, fresh read needed) is not
        // taken again by a later round of this run.
        var dirtyIds = await db.Devices.Where(d => d.Dirty && d.TopdeskReadAt != null).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync(ct);
        if (dirtyIds.Count == 0) return 0;
        // The software catalog stays in memory for the whole stage and is not tracked: new products and versions are
        // added to the context, a changed version is tracked from then on (TrackerExtensions.Tracked).
        var products = ProductCatalog.Index(await db.SoftwareProducts.AsNoTracking().ToListAsync(ct));
        var versions = await db.SoftwareVersions.AsNoTracking().ToListAsync(ct);
        var catalog = new SoftwareCatalog(products, ProductCatalog.ByVersion(versions), versions.ToDictionary(v => v.Id, v => v.ProductId),
            versions.ToDictionary(v => v.Id), products.Products.ToDictionary(p => p.Id));
        var processed = 0;
        ctx.Progress?.Expect(dirtyIds.Count);
        foreach (var ids in dirtyIds.Chunk(Math.Max(1, ChunkSize)))
        {
            processed += await ProcessChunkAsync(db, ids, catalog, ctx, ct);
            // Everything of this round is saved: let go of it before the next one.
            db.ReleaseSaved();
        }
        return processed;
    }

    /// <summary>Devices, and software assets, whose grids are compared with TOPdesk in one run: one request per grid. Tests raise it.</summary>
    internal static int GridChecksPerRun { get; set; } = 100;
    /// <summary>A little under an hour, so a run every hour does not skip every other one.</summary>
    internal static readonly TimeSpan GridCheckInterval = TimeSpan.FromMinutes(55);
    /// <summary>A grid TOPdesk keeps in another form than written is not written again every hour.</summary>
    internal static readonly TimeSpan UnsettledGridInterval = TimeSpan.FromDays(7);
    /// <summary>After so many failed comparisons in a run the rest waits for the next one.</summary>
    internal const int MaxGridCheckErrors = 3;

    /// <summary>
    /// Compares the grids TopFeed wrote to hardware assets with TOPdesk, where someone may have changed them. Each device
    /// is compared about once an hour, the longest unchecked first, and at most <see cref="GridChecksPerRun"/> in a run
    /// (more for a large fleet, so that each has its turn within a day). A grid that differs is written again: its device
    /// is marked, and the merge of this run writes it like any other change (dry run and write review included).
    /// </summary>
    public async Task<GridCheckStats> CheckGridsAsync(TopFeedDbContext db, ProcessContext ctx, CancellationToken ct)
    {
        string sourcesGrid = ctx.Mapping.SourcesGridFieldId, softwareGrid = ctx.Mapping.InstalledSoftwareGridFieldId, networkGrid = ctx.Mapping.NetworkGridFieldId, drivesGrid = ctx.Mapping.DrivesGridFieldId,
            accountsGrid = ctx.Mapping.AccountsGridFieldId;
        bool hasSources = !string.IsNullOrWhiteSpace(sourcesGrid), hasSoftware = !string.IsNullOrWhiteSpace(softwareGrid), hasNetwork = !string.IsNullOrWhiteSpace(networkGrid),
            hasDrives = !string.IsNullOrWhiteSpace(drivesGrid), hasAccounts = !string.IsNullOrWhiteSpace(accountsGrid);
        if (!hasSources && !hasSoftware && !hasNetwork && !hasDrives && !hasAccounts) return new(0, 0, null);
        var limit = Math.Max(GridChecksPerRun, await db.Devices.CountAsync(d => d.TopdeskReadAt != null, ct) / 24 + 1);
        // A marked device is merged in this run anyway; its grids are compared once that is done.
        var due = await db.Devices.Where(d => !d.Dirty && d.TopdeskReadAt != null && !d.TopdeskArchived && !d.IgnoreDynamicSync
                && (d.GridCheckAfter == null || d.GridCheckAfter <= ctx.Now)
                && ((hasSources && d.SourcesGridHash != null && d.SourcesGridHash != "")
                    || (hasSoftware && d.SoftwareGridHash != null && d.SoftwareGridHash != "")
                    || (hasNetwork && d.NetworkGridHash != null && d.NetworkGridHash != "")
                    || (hasDrives && d.DrivesGridHash != null && d.DrivesGridHash != "")
                    || (hasAccounts && d.AccountsGridHash != null && d.AccountsGridHash != "")))
            .OrderBy(d => d.GridCheckAfter != null).ThenBy(d => d.GridCheckAfter).ThenBy(d => d.Id).Select(d => d.Id).Take(limit).ToListAsync(ct);
        int compared = 0, changed = 0, errors = 0;
        string? error = null;
        ctx.Progress?.Expect(due.Count);
        foreach (var ids in due.Chunk(Math.Max(1, ChunkSize)))
        {
            var devices = await db.Devices.Where(d => ids.Contains(d.Id)).ToListAsync(ct);
            var records = (await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted)
                .OrderBy(r => r.Id).ToListAsync(ct)).ToLookup(r => r.DeviceId!.Value, r => (Entity: r, Record: SourceRecordJson.Read(r.NormalizedJson, null)));
            var installed = (await (from s in db.DeviceSoftware.AsNoTracking()
                                    join v in db.SoftwareVersions.AsNoTracking() on s.VersionId equals v.Id
                                    join p in db.SoftwareProducts.AsNoTracking() on v.ProductId equals p.Id
                                    where ids.Contains(s.DeviceId)
                                    select new { Install = s, v.Version, Product = p }).ToListAsync(ct)).ToLookup(x => x.Install.DeviceId);
            foreach (var d in devices)
            {
                if (error is not null && errors >= MaxGridCheckErrors) break;
                var recs = records[d.Id].ToList();
                // Also after an error: one asset that cannot be read must not come first in every run.
                d.GridCheckAfter = ctx.Now + GridCheckInterval;
                if (hasSources)
                {
                    var rows = SourcesRows(recs, ctx);
                    if (await DiffersAsync(d, sourcesGrid, d.SourcesGridHash, SourcesGridBuilder.Hash(sourcesGrid, rows), rows.Select(SourcesGridBuilder.ToTopdesk).ToList(), SourcesGridBuilder.RowKey))
                        d.SourcesGridHash = "";
                }
                if (hasNetwork)
                {
                    var rows = NetworkRows(recs);
                    if (await DiffersAsync(d, networkGrid, d.NetworkGridHash, NetworkGrid.Hash(networkGrid, rows), rows.Select(NetworkGrid.ToTopdesk).ToList(), NetworkGrid.RowKey))
                        d.NetworkGridHash = "";
                }
                if (hasDrives)
                {
                    var rows = DriveRows(recs);
                    if (await DiffersAsync(d, drivesGrid, d.DrivesGridHash, DrivesGrid.Hash(drivesGrid, rows), rows.Select(DrivesGrid.ToTopdesk).ToList(), DrivesGrid.RowKey))
                        d.DrivesGridHash = "";
                }
                if (hasAccounts)
                {
                    var rows = AccountRows(recs);
                    if (await DiffersAsync(d, accountsGrid, d.AccountsGridHash, AccountsGrid.Hash(accountsGrid, rows), rows.Select(AccountsGrid.ToTopdesk).ToList(), AccountsGrid.RowKey))
                        d.AccountsGridHash = "";
                }
                if (hasSoftware)
                {
                    var rows = SoftwareRows(installed[d.Id].Select(x => (x.Install, x.Version, x.Product)));
                    if (await DiffersAsync(d, softwareGrid, d.SoftwareGridHash, InstalledSoftwareGrid.Hash(softwareGrid, rows), rows.Select(InstalledSoftwareGrid.ToTopdesk).ToList(), InstalledSoftwareGrid.RowKey))
                        d.SoftwareGridHash = "";
                }
                ctx.Progress?.Advance();
            }
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();
            if (errors >= MaxGridCheckErrors) break;
        }
        return new(compared, changed, error);

        async Task<bool> DiffersAsync(DeviceEntity d, string fieldId, string? written, string hash, List<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string> key)
        {
            // Never written, already known to differ, or about to change: there is nothing to compare with.
            if (string.IsNullOrEmpty(written) || written != hash || errors >= MaxGridCheckErrors) return false;
            GridDifference difference;
            try { difference = await ctx.Topdesk.CompareGridAsync(d.TopdeskAssetId, fieldId, rows, key, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                errors++;
                error ??= $"{d.TopdeskName}: {ex.Message}";
                return false;
            }
            compared++;
            if (!difference.Any) return false;
            changed++;
            ctx.GridDifferences[(d.Id, fieldId)] = difference.ToString();
            d.Dirty = true;
            d.DirtyReason = "a list was changed in TOPdesk";
            return true;
        }
    }

    /// <summary>
    /// After a grid was written because it differed: does TOPdesk show it as written now? When it keeps a value in another
    /// form (a date column, say), the grid would differ at every comparison and be written every hour.
    /// </summary>
    private static async Task SettleAsync(DeviceEntity d, string fieldId, string? before, List<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string> key,
        ProcessContext ctx, CancellationToken ct)
    {
        if (before != "" || !await IsUnsettledAsync(ctx.Topdesk, d.TopdeskAssetId, fieldId, rows, key, ct)) return;
        d.GridCheckAfter = ctx.Now + UnsettledGridInterval;
        ctx.UnsettledGrids.Add(d.TopdeskName);
    }

    internal static async Task<bool> IsUnsettledAsync(ITopdeskClient topdesk, string assetId, string fieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyList<string> key, CancellationToken ct)
    {
        try { return (await topdesk.CompareGridAsync(assetId, fieldId, rows, key, ct)).Any; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return false; } // written all the same; the next comparison tells
    }

    private sealed record SoftwareCatalog(
        ProductCatalog.ProductIndex Products,
        Dictionary<(Guid ProductId, string VersionKey), SoftwareVersionEntity> VersionsByKey,
        Dictionary<Guid, Guid> ProductByVersionId,
        Dictionary<Guid, SoftwareVersionEntity> VersionById,
        Dictionary<Guid, SoftwareProductEntity> ProductById);

    private static async Task<int> ProcessChunkAsync(TopFeedDbContext db, Guid[] ids, SoftwareCatalog catalog, ProcessContext ctx, CancellationToken ct)
    {
        var (products, versionsByKey, productByVersionId, versionById, productById) = catalog;
        var merger = new FieldMerger(ctx.Rules.ToMergePolicy());
        var softwareRules = ctx.Rules.ToSoftwareRules();
        var mergePolicy = ctx.Rules.ToMergePolicy();
        var dirty = await db.Devices.Where(d => ids.Contains(d.Id)).OrderBy(d => d.Id).ToListAsync(ct);
        var assetIds = dirty.Select(d => d.TopdeskAssetId).ToList();
        // Records are only read here. In the order they were first stored (the ID is time-ordered), so the order of a
        // device's records, and with it the order of the sources in what is planned, does not depend on where the
        // database happens to keep the rows.
        var records = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted)
            .OrderBy(r => r.Id).ToListAsync(ct);
        var byDevice = records.GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        // The software reports are stored apart from the records: loaded for the records whose report counts (UpdateSoftware).
        var software = await SourceRecordJson.SoftwareOfAsync(db,
            records.Where(r => r.SupersededBy is null && !r.IsWeakLink && !r.IdentityUnstable).Select(r => r.Id).ToList(), ct);
        // Preload per-device state to avoid N+1 queries and O(N²) ChangeTracker.Local scans.
        var pushedByAsset = (await db.PushedState.Where(p => assetIds.Contains(p.TopdeskAssetId)).ToListAsync(ct))
            .GroupBy(p => p.TopdeskAssetId).ToDictionary(g => g.Key, g => g.ToDictionary(p => p.FieldId));
        var relationsByDevice = await db.Relations.Where(r => ids.Contains(r.ChildDeviceId)).ToDictionaryAsync(r => r.ChildDeviceId, ct);
        var deviceSwByDevice = (await db.DeviceSoftware.Where(s => ids.Contains(s.DeviceId)).ToListAsync(ct))
            .GroupBy(s => s.DeviceId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var d in dirty)
        {
            ctx.Progress?.Advance();
            var recs = byDevice.GetValueOrDefault(d.Id) ?? [];
            if (recs.Any(r => r.MatchOutcome == "Conflict"))
            {
                ctx.Actions.Cover(PendingSlot.DeviceScope(d.Id));
                d.DirtyReason = "Waiting for identity review";
                continue;
            }
            // Carry forward the persisted LastSeenAt when the source payload omitted a date (e.g. powered-off vCenter VM)
            // so staleness calculations do not treat years-old null-date records as permanently fresh.
            var parsed = recs.Select(r =>
            {
                var rec = SourceRecordJson.Read(r.NormalizedJson, software.GetValueOrDefault(r.Id));
                if (rec.LastSeen is null && r.LastSeenAt is not null) rec = rec with { LastSeen = r.LastSeenAt };
                return (Entity: r, Record: rec);
            }).ToList();
            var linked = parsed.Select(p => new LinkedRecord(p.Record, p.Entity.SupersededBy is not null, p.Entity.IdentityUnstable, p.Entity.IsWeakLink)).ToList();
            var previous = Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson);
            var outage = parsed.Where(p => ctx.IntegrationsInOutage.Contains(p.Entity.IntegrationId)).Select(p => p.Record.Source).ToHashSet();
            var merged = merger.Merge(linked, ctx.Now, outage, previous);

            // Classification (spec 16.2) becomes part of the merged state.
            var fields = new Dictionary<string, MergedField>(merged.Fields);
            var cls = DeviceClassifier.Classify(merged);
            // What the device is comes from its data, whatever template the asset is in.
            if (cls.Type == DeviceType.Server)
            {
                var why = cls.Reason;
                fields[FieldKeys.ServerType] = new(cls.ServerType == ServerType.Virtual ? "virtual" : "bare_metal", SourceKind.Topdesk, "classifier", ctx.Now, why);
                fields[FieldKeys.ServerRole] = new(cls.ServerRole == ServerRole.Hypervisor ? "hypervisor" : "os", SourceKind.Topdesk, "classifier", ctx.Now, why);
            }
            // What the sources show, as a value that can be mapped to a TOPdesk field. The thresholds are applied by the
            // alert step, which marks the device for a new merge when the state changes; here only "no source" is new.
            var activityState = recs.Count == 0 ? "orphan" : d.ActivityState == "orphan" ? "active" : d.ActivityState;
            fields[FieldKeys.Activity] = new(activityState == "active" ? "Active" : "Inactive", SourceKind.Topdesk, "activity", ctx.Now,
                activityState switch { "active" => "seen by a source within the inactivity threshold", "orphan" => "in no source", _ => "not seen for longer than the inactivity threshold, or reported as disabled" });
            // The serial number alone is not enough: other manufacturers can have the same one.
            var serial = merged.Get(FieldKeys.Serial);
            if (DeviceLinks.IsLenovo(merged.Get(FieldKeys.Manufacturer), serial)
                && Core.Normalization.SerialNormalizer.Normalize(serial) is { } key && ctx.Warranties.TryGetValue(key, out var warranty))
                foreach (var (field, value) in warranty.Warranty.Fields())
                    fields[field] = new(value, SourceKind.Lenovo, key, warranty.At, "looked up at Lenovo by the serial number");
            // Found by the stage before this one. What was merged last time does not stay: an address can have moved.
            fields.Remove(FieldKeys.DnsNames);
            fields.Remove(FieldKeys.DnsAliases);
            var dns = Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? [];
            if (DeviceDnsName.Text(dns, aliases: false) is { } names)
                fields[FieldKeys.DnsNames] = new(names, SourceKind.ActiveDirectory, "DNS", ctx.Now, "static entries in DNS with an address of this device");
            if (DeviceDnsName.Text(dns, aliases: true) is { } aliases)
                fields[FieldKeys.DnsAliases] = new(aliases, SourceKind.ActiveDirectory, "DNS", ctx.Now, "aliases (CNAME) in DNS that lead to this device");
            merged = merged with { Fields = fields };

            // Template routing: only a rule that holds and flags raises "Wrong template", never the fallback template.
            var sources = parsed.Where(p => p.Entity.SupersededBy is null).Select(p => p.Record.Source.ToString()).Distinct().ToList();
            var choice = TemplateAssignment.ForDevice(ctx.Mapping, merged, sources, cls);
            var wrong = choice is { Flag: true, Template: { } target } && d.TemplateKey is not null && target.Key != d.TemplateKey;
            d.SuggestedTemplateKey = wrong ? choice.Template!.Key : null;
            d.SuggestedTemplateReason = wrong ? choice.Reason : null;

            WriteHistory(db, d, previous, fields, ctx.Now);
            d.MergedJson = Json.Write(fields);
            d.MergedAt = ctx.Now;
            d.ServerType = cls.ServerType.ToString();
            d.ServerRole = cls.ServerRole.ToString();
            // The agent reports the VDI vendor (citrix, horizon, avd). Non-persistent desktops never link (out of scope),
            // so a linked device with a vendor is a persistent VDI desktop.
            var vdi = parsed.Where(p => p.Entity.SupersededBy is null).Select(p => p.Record.Field("vdi")).FirstOrDefault(v => v is not null);
            var isVirtualClient = cls.ServerType == ServerType.Virtual
                || string.Equals(merged.Get(FieldKeys.IsVirtual), "true", StringComparison.OrdinalIgnoreCase)
                || Core.Normalization.ManufacturerNormalizer.IsHypervisorVendor(Core.Normalization.ManufacturerNormalizer.Normalize(merged.Get(FieldKeys.Manufacturer)));
            d.DeviceType = cls.Type.ToString();
            d.DeviceClass = cls.Type switch
            {
                DeviceType.Phone or DeviceType.Tablet => nameof(DeviceClass.Mobile),
                DeviceType.Server => nameof(DeviceClass.Server),
                _ when vdi is not null => nameof(DeviceClass.VdiPersistent),
                _ => isVirtualClient ? nameof(DeviceClass.Virtual) : nameof(DeviceClass.Physical),
            };
            d.LastSeenAt = parsed.Where(p => p.Entity.SupersededBy is null).Select(p => p.Entity.LastSeenAt).Max();
            d.LastStrongSeenAt = parsed
                .Where(p => p.Entity.SupersededBy is null && !p.Entity.IsWeakLink && !p.Entity.IdentityUnstable)
                .Where(p => SourceCapabilities.For(p.Record.Source).CountsForActivity)
                .Select(p => p.Entity.LastSeenAt).Max();
            // "inactive" is set by the alert step, which knows the thresholds; here only "no source" changes.
            d.ActivityState = recs.Count == 0 ? "orphan" : d.ActivityState == "orphan" ? "active" : d.ActivityState;

            var causing = parsed.Select(p => p.Entity.IntegrationId).Distinct().ToList();
            // Everything pending for this device is computed again now: what is not confirmed below leaves the list.
            ctx.Actions.Cover(PendingSlot.DeviceScope(d.Id));
            var executedBefore = ctx.Actions.Executed;
            // A template that is not (or no longer) on the mapping page has no fields to write, and waiting does not
            // change that: the device is finished without writes to its asset, like an ignored one.
            var writable = !(d.IgnoreDynamicSync || d.TopdeskArchived || ctx.Mapping.Template(d.TemplateKey) is null);
            if (!writable || ctx.Mapping.Template(d.TemplateKey) is not { } template) { d.ManualConflictsJson = null; d.WriteNotesJson = null; }
            else
            {
                var pushed = pushedByAsset.TryGetValue(d.TopdeskAssetId, out var pm) ? pm : pushedByAsset[d.TopdeskAssetId] = new();
                if (!await ReconcileFieldsAsync(db, d, template, merged, pushed, causing, ctx, ct))
                {
                    d.DirtyReason = "TOPdesk asset needs a fresh read";
                    continue;
                }
                await ReconcileRelationAsync(db, d, parsed, relationsByDevice, ctx, ct);
                await ReconcileSourcesGridAsync(d, parsed, causing, ctx, ct);
                await ReconcileNetworkGridAsync(d, parsed, causing, ctx, ct);
                await ReconcileDrivesGridAsync(d, parsed, causing, ctx, ct);
                await ReconcileAccountsGridAsync(d, parsed, causing, ctx, ct);
            }
            var currentSw = deviceSwByDevice.TryGetValue(d.Id, out var swList) ? swList : deviceSwByDevice[d.Id] = [];
            UpdateSoftware(db, d, parsed, currentSw, products, versionsByKey, productByVersionId, versionById, productById, mergePolicy, softwareRules, ctx.IntegrationsInOutage, ctx.SoftwareImportOff, ctx.Now);
            if (writable) await ReconcileInstalledSoftwareGridAsync(d, currentSw, versionById, productById, causing, ctx, ct);
            d.Dirty = false;
            d.DirtyReason = null;
            d.UpdatedAt = ctx.Now;
            // Persist immediately whenever a live TOPdesk write happened so PushedState/Hashes never drift on a later failure.
            if (ctx.Actions.Executed > executedBefore) await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
        return dirty.Count;
    }

    private static void WriteHistory(TopFeedDbContext db, DeviceEntity d, Dictionary<string, MergedField>? previous, Dictionary<string, MergedField> current, DateTimeOffset now)
    {
        foreach (var (key, f) in current)
        {
            var old = previous?.GetValueOrDefault(key);
            if (old?.Value == f.Value) continue;
            db.FieldHistory.Add(new DeviceFieldHistoryEntity
            {
                DeviceId = d.Id, FieldKey = key, OldValue = old?.Value, NewValue = f.Value, Source = f.Source.ToString(), Reason = f.Reason, At = now,
            });
        }
    }

    /// <returns>False when the asset must be looked at again in the next run (the device stays marked); true otherwise.</returns>
    private static async Task<bool> ReconcileFieldsAsync(TopFeedDbContext db, DeviceEntity d, AssetTemplate template, MergedDevice merged,
        Dictionary<string, TopdeskPushedStateEntity> pushed, IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        d.ManualConflictsJson = null;
        // Dropdown fields take an option ID: translate the value by the mapping's translations or the option names.
        var mappings = template.Fields.Select(m => m.WithOptions(ctx.DropdownOptions.GetValueOrDefault(m.TopdeskFieldId))).ToList();
        merged = WithCardKey(merged, d, mappings, ctx);
        var current = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? new();
        merged = WithoutOldDnsNames(merged, mappings, current, pushed, ctx);
        var diff = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings, LocalTime.ParseDate);
        d.ManualConflictsJson = diff.Conflicts.Count > 0 ? Json.Write(diff.Conflicts) : null;
        d.WriteNotesJson = diff.Skipped.Count > 0 ? Json.Write(diff.Skipped) : null;
        if (diff.IsEmpty) return true;

        // The DNS names come from an integration that need not know the device itself. When that one is in dry run, only the
        // names wait for it, and not everything else about the device.
        var dnsFrom = (Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? []).Select(n => n.Integration).Distinct().ToList();
        if (dnsFrom.Count == 0) dnsFrom = [.. ctx.DnsReadBy];
        var holdDns = diff.Changes.Any(IsDns) && !ctx.Actions.IsDry(WriteKind.TopdeskFieldUpdate, causing) && ctx.Actions.IsDry(WriteKind.TopdeskFieldUpdate, dnsFrom);
        List<FieldChange> ToWrite(TopdeskChangeSet set) => set.Changes.Where(c => !holdDns || !IsDns(c)).ToList();
        if (holdDns)
        {
            await ctx.Actions.RunAsync(Plan(diff.Changes.Where(IsDns).ToList()), () => Task.CompletedTask, PendingSlot.Device(d.Id, "dns"), ct);
            diff = diff with { Changes = ToWrite(diff) };
            if (diff.IsEmpty) return true;
        }

        if (diff.Changes.Any(c => c.FieldKey == FieldKeys.Serial && !string.IsNullOrWhiteSpace(c.CurrentValue)))
            ctx.Actions.RecordSerial(causing);
        var slot = PendingSlot.Device(d.Id, "fields");
        // Only null empties a field, also one that is no text field.
        var payload = diff.Changes.ToDictionary(c => c.TopdeskFieldId, c => c.NewValue.Length == 0 ? null : c.NewValue);
        PlannedAction Plan(IReadOnlyList<FieldChange> changes) => new(
            WriteKind.TopdeskFieldUpdate, d.TopdeskAssetId,
            $"Update {d.TopdeskName}: {string.Join(", ", changes.Select(c => c.FieldKey))}",
            Json.Write(changes.ToDictionary(c => c.TopdeskFieldId, c => c.CurrentValue)),
            Json.Write(changes.ToDictionary(c => c.TopdeskFieldId, c => (string?)c.NewValue)),
            string.Join("; ", changes.Select(c => $"{c.FieldKey}: {c.Reason}")),
            d.Id, changes.Any(IsDns) ? causing.Union(dnsFrom).ToList() : causing);
        var plan = Plan(diff.Changes);
        if (!ctx.Actions.IsDry(plan.Kind, causing))
        {
            TopdeskAsset? asset;
            try { asset = await ctx.Topdesk.GetAssetAsync(d.TopdeskAssetId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await ctx.Actions.RecordFailureAsync(plan, ex.Message, slot);
                return false;
            }
            // The stored copy is not the asset any more. This run writes nothing that differs from its preview, but the
            // next one must plan against the asset as it is now: with incremental reads no read brings it otherwise.
            if (asset == null || asset.TemplateId != d.TopdeskTemplateId)
            {
                await TopdeskReader.RequestFullReadAsync(db, ct);
                await ctx.Actions.RecordFailureAsync(plan, "The asset is missing or has changed template. Retrying after a full read.", slot);
                return false;
            }
            if (!CanWrite(d, asset, ctx))
            {
                TopdeskReader.Refresh(d, asset, ctx.Mapping, ctx.Now);
                await ctx.Actions.RecordFailureAsync(plan, "The asset is archived or ignored.", slot);
                return false;
            }
            // A field the list has and this answer does not is empty now, not unread: see TopdeskDiff.Compute.
            var known = current.Keys;
            current = asset.Fields.ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var field in known) current.TryAdd(field, null);
            var fresh = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings, LocalTime.ParseDate);
            d.ManualConflictsJson = fresh.Conflicts.Count > 0 ? Json.Write(fresh.Conflicts) : null;
            if (!diff.Changes.SequenceEqual(ToWrite(fresh)))
            {
                TopdeskReader.Refresh(d, asset, ctx.Mapping, ctx.Now);
                await ctx.Actions.RecordFailureAsync(plan, "TOPdesk fields changed after the preview. Retrying with the current values.", slot);
                return false;
            }
        }

        // A value TOPdesk refuses (an option the dropdown does not have, say) must not hold back the other fields of the
        // asset: they are written without it, and the refused one is recorded as failed and shown on the device page.
        // Also when it is the only field left to write, as it is from the second run on: its note must stay.
        var refused = new List<(string Field, string? Message)>();
        var ok = await ctx.Actions.RunAsync(plan, async () =>
        {
            try { await ctx.Topdesk.UpdateAssetAsync(d.TopdeskAssetId, payload, ct); }
            catch (TopdeskApiException ex) when (ex.FieldErrors().Where(e => payload.ContainsKey(e.Field)).DistinctBy(e => e.Field).ToList() is { Count: > 0 } bad)
            {
                refused.AddRange(bad);
                var rest = payload.Where(kv => bad.All(b => b.Field != kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (rest.Count > 0) await ctx.Topdesk.UpdateAssetAsync(d.TopdeskAssetId, rest, ct);
            }
        }, slot, ct);
        if (!ok) return true;
        if (refused.Count > 0)
        {
            var texts = refused.Select(r =>
            {
                var change = diff.Changes.First(c => c.TopdeskFieldId == r.Field);
                return $"{change.FieldKey}: TOPdesk refused '{change.NewValue}' in field {r.Field}{(r.Message is null ? "" : $" ({r.Message})")}";
            }).ToList();
            d.WriteNotesJson = Json.Write(diff.Skipped.Concat(texts).ToList());
            var refusedPayload = payload.Where(kv => refused.Any(r => r.Field == kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            await ctx.Actions.RecordFailureAsync(plan with
            {
                Summary = $"Update {d.TopdeskName}: {string.Join(", ", diff.Changes.Where(c => refusedPayload.ContainsKey(c.TopdeskFieldId)).Select(c => c.FieldKey))}"
                          + (refusedPayload.Count < payload.Count ? " (refused; the other fields were written)" : " (refused)"),
                After = Json.Write(refusedPayload),
            }, string.Join("; ", texts));
        }
        foreach (var c in diff.Changes.Where(c => refused.All(r => r.Field != c.TopdeskFieldId)))
        {
            if (pushed.TryGetValue(c.TopdeskFieldId, out var p)) { p.Value = c.NewValue; p.PushedAt = ctx.Now; }
            else
            {
                p = new TopdeskPushedStateEntity { TopdeskAssetId = d.TopdeskAssetId, FieldId = c.TopdeskFieldId, Value = c.NewValue, PushedAt = ctx.Now };
                db.PushedState.Add(p);
                pushed[c.TopdeskFieldId] = p;
            }
            current[c.TopdeskFieldId] = c.NewValue;
        }
        d.TopdeskFieldsJson = Json.Write(current);
        d.TopdeskSerial = TopdeskSerial.Of(ctx.Mapping, d.TemplateKey, current, (field, value) =>
            ctx.DropdownOptions.GetValueOrDefault(field)?.FirstOrDefault(o => string.Equals(o.Id, value, StringComparison.OrdinalIgnoreCase)).Name);
        return true;
    }

    /// <summary>
    /// The key of the asset's card in TOPdesk, as one more value to write. Only here: it is no value of the device, so it is
    /// not kept with the merged ones and leaves no trace in the field history.
    /// </summary>
    private static MergedDevice WithCardKey(MergedDevice merged, DeviceEntity d, List<FieldMapping> mappings, ProcessContext ctx)
    {
        var field = ctx.Mapping.CardKeyFieldId.Trim();
        if (field.Length == 0 || ctx.CardKeys?.KeyFor(d.TopdeskAssetId) is not { } key) return merged;
        mappings.Add(new FieldMapping(AssetCardKeys.FieldKey, field, FieldOwnership.TopFeedOwns));
        return merged with
        {
            Fields = new Dictionary<string, MergedField>(merged.Fields)
            {
                [AssetCardKeys.FieldKey] = new MergedField(key, SourceKind.Topdesk, d.TopdeskAssetId, null, "key of the TopFeed card of this asset"),
            },
        };
    }

    private static bool IsDns(FieldChange c) => c.FieldKey is FieldKeys.DnsNames or FieldKeys.DnsAliases;

    /// <summary>
    /// A value nobody reports any more stays in TOPdesk. Not so a DNS name: it leads somewhere else now, or nowhere. What
    /// TopFeed wrote is emptied, as long as DNS is read. Only here, like the card key: an empty text is no value of the device.
    /// </summary>
    private static MergedDevice WithoutOldDnsNames(MergedDevice merged, List<FieldMapping> mappings, Dictionary<string, string?> current,
        Dictionary<string, TopdeskPushedStateEntity> pushed, ProcessContext ctx)
    {
        if (ctx.DnsReadBy.Count == 0) return merged;
        var gone = mappings.Where(m => m.FieldKey is FieldKeys.DnsNames or FieldKeys.DnsAliases && merged.Get(m.FieldKey) is null
            && !string.IsNullOrWhiteSpace(current.GetValueOrDefault(m.TopdeskFieldId)) && !string.IsNullOrWhiteSpace(pushed.GetValueOrDefault(m.TopdeskFieldId)?.Value)).Select(m => m.FieldKey).Distinct().ToList();
        return gone.Count == 0 ? merged : merged with
        {
            Fields = merged.Fields.Concat(gone.Select(key => KeyValuePair.Create(key, new MergedField("", SourceKind.ActiveDirectory, "DNS", null, "no name in DNS leads to this device any more")))).ToDictionary(),
        };
    }

    private static async Task CheckTargetAsync(DeviceEntity device, ProcessContext ctx, CancellationToken ct)
    {
        var asset = await ctx.Topdesk.GetAssetAsync(device.TopdeskAssetId, ct);
        if (!CanWrite(device, asset, ctx))
            throw new InvalidOperationException("The asset is missing, archived, ignored or has changed template.");
    }

    private static bool CanWrite(DeviceEntity device, TopdeskAsset? asset, ProcessContext ctx) =>
        asset != null && !asset.Archived && asset.TemplateId == device.TopdeskTemplateId &&
        !TopdeskReader.IsTrue(asset.Fields.GetValueOrDefault(ctx.Mapping.IgnoreFieldId));

    private static IReadOnlyList<SourceGridRow> SourcesRows(List<(SourceRecordEntity Entity, SourceRecord Record)> recs, ProcessContext ctx) =>
        SourcesGridBuilder.Order(recs.Where(r => r.Entity.SupersededBy is null).Select(r =>
        {
            var info = ctx.Integrations.TryGetValue(r.Entity.IntegrationId, out var i) ? i : (Name: r.Entity.IntegrationId, BaseUrl: null);
            return SourcesGridBuilder.Row(r.Record, info.Name, info.BaseUrl, r.Entity.IsWeakLink, r.Entity.FirstSeenAt);
        }));

    private static IReadOnlyList<NetworkAdapterRow> NetworkRows(List<(SourceRecordEntity Entity, SourceRecord Record)> recs) =>
        NetworkGrid.Rows(recs.Where(r => r.Entity.SupersededBy is null)
            .SelectMany(r => r.Record.Adapters.Select(a => new ReportedAdapter(a, r.Record.Source, r.Entity.LastSeenAt))));

    private static IReadOnlyList<DriveRow> DriveRows(List<(SourceRecordEntity Entity, SourceRecord Record)> recs) =>
        DrivesGrid.Rows(DriveList.Choose(recs.Where(r => r.Entity.SupersededBy is null).Select(r => (r.Record, r.Entity.LastSeenAt))));

    /// <summary>The accounts of the newest push agent record that reported accounts and access.</summary>
    private static IReadOnlyList<AccountRow> AccountRows(List<(SourceRecordEntity Entity, SourceRecord Record)> recs) =>
        AccountsGrid.Rows(recs.Where(r => r.Entity.SupersededBy is null && r.Record.Access is not null)
            .OrderByDescending(r => r.Entity.LastSeenAt).Select(r => r.Record.Access).FirstOrDefault());

    private static IReadOnlyList<InstalledSoftwareRow> SoftwareRows(IEnumerable<(DeviceSoftwareEntity Install, string Version, SoftwareProductEntity Product)> installed) =>
        InstalledSoftwareGrid.Order(installed.Where(x => !x.Product.Excluded).Select(x => new InstalledSoftwareRow(x.Product.DisplayName, x.Version, x.Product.Publisher,
            Enum.TryParse<SourceKind>(x.Install.Source, out var k) ? SourcesGridBuilder.DisplayName(k) : x.Install.Source, x.Install.MissingSince)));

    /// <summary>
    /// The grid on the asset that lists the systems the device is known to. Written only when the rows change, and only
    /// when a grid field is configured.
    /// </summary>
    private static async Task ReconcileSourcesGridAsync(DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.SourcesGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = SourcesRows(recs, ctx);
        var before = d.SourcesGridHash;
        var gridRows = rows.Select(SourcesGridBuilder.ToTopdesk).ToList();
        var hash = SourcesGridBuilder.Hash(fieldId, rows);
        // Nothing written yet and nothing to write: leave the asset alone.
        if (hash == d.SourcesGridHash || (rows.Count == 0 && d.SourcesGridHash is null)) return;
        var ok = await ctx.Actions.RunListAsync(new PlannedAction(
                WriteKind.TopdeskSourcesGrid, d.TopdeskAssetId,
                rows.Count == 0 ? $"Sources of {d.TopdeskName}: none" : $"Sources of {d.TopdeskName}: {string.Join(", ", rows.Select(r => r.Source).Distinct())}",
                ListBefore(before), GridChange.Rows(rows), GridReason(d, fieldId, before, "the list of sources changed", ctx), d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                return await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, gridRows, SourcesGridBuilder.RowKey, ct);
            },
            SourcesGridBuilder.RowKey, PendingSlot.Device(d.Id, "sources"), ct);
        if (!ok) return;
        d.SourcesGridHash = hash; // only when really written
        await SettleAsync(d, fieldId, before, gridRows, SourcesGridBuilder.RowKey, ctx, ct);
    }

    /// <summary>
    /// The grid on the asset that lists the software installed on the device, as the device page shows it (installations
    /// that a source no longer lists stay until they are removed after two reports and 7 days; the status column says so).
    /// Written only when a title, version, publisher, source or status changes, and only when a grid field is configured.
    /// </summary>
    private static async Task ReconcileInstalledSoftwareGridAsync(DeviceEntity d, List<DeviceSoftwareEntity> installed,
        Dictionary<Guid, SoftwareVersionEntity> versionById, Dictionary<Guid, SoftwareProductEntity> productById,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.InstalledSoftwareGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = SoftwareRows(installed
            .Select(s => (Install: s, Version: versionById.GetValueOrDefault(s.VersionId)))
            .Where(x => x.Version is not null && productById.ContainsKey(x.Version.ProductId))
            .Select(x => (x.Install, x.Version!.Version, productById[x.Version.ProductId])));
        var before = d.SoftwareGridHash;
        var gridRows = rows.Select(InstalledSoftwareGrid.ToTopdesk).ToList();
        var missing = rows.Count(r => r.MissingSince is not null);
        var hash = InstalledSoftwareGrid.Hash(fieldId, rows);
        if (hash == d.SoftwareGridHash || (rows.Count == 0 && d.SoftwareGridHash is null)) return;
        var ok = await ctx.Actions.RunListAsync(new PlannedAction(
                WriteKind.TopdeskInstalledSoftwareGrid, d.TopdeskAssetId,
                $"Installed software of {d.TopdeskName}: {rows.Count} title(s)" + (missing > 0 ? $", {missing} no longer reported" : ""),
                ListBefore(before), GridChange.Rows(rows), GridReason(d, fieldId, before, "the installed software changed", ctx), d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                return await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, gridRows, InstalledSoftwareGrid.RowKey, ct);
            },
            InstalledSoftwareGrid.RowKey, PendingSlot.Device(d.Id, "software"), ct);
        if (!ok) return;
        d.SoftwareGridHash = hash; // only when really written
        await SettleAsync(d, fieldId, before, gridRows, InstalledSoftwareGrid.RowKey, ctx, ct);
    }

    /// <summary>
    /// The grid on the asset that lists the network adapters of the device, from the current records (not replaced by a
    /// newer record of the same source). Written only when an adapter, its type, description or addresses change.
    /// </summary>
    private static async Task ReconcileNetworkGridAsync(DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.NetworkGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = NetworkRows(recs);
        var before = d.NetworkGridHash;
        var gridRows = rows.Select(NetworkGrid.ToTopdesk).ToList();
        var hash = NetworkGrid.Hash(fieldId, rows);
        if (hash == d.NetworkGridHash || (rows.Count == 0 && d.NetworkGridHash is null)) return;
        var ok = await ctx.Actions.RunListAsync(new PlannedAction(
                WriteKind.TopdeskNetworkGrid, d.TopdeskAssetId,
                $"Network adapters of {d.TopdeskName}: {rows.Count}",
                ListBefore(before), GridChange.Rows(rows), GridReason(d, fieldId, before, "the network adapters changed", ctx), d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                return await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, gridRows, NetworkGrid.RowKey, ct);
            },
            NetworkGrid.RowKey, PendingSlot.Device(d.Id, "network"), ct);
        if (!ok) return;
        d.NetworkGridHash = hash; // only when really written
        await SettleAsync(d, fieldId, before, gridRows, NetworkGrid.RowKey, ctx, ct);
    }

    /// <summary>
    /// The grid on the asset that lists the drives of the device, from the source that knows them best. Written only when a
    /// drive or its volumes change or its used space moves to another 5 % step.
    /// </summary>
    private static async Task ReconcileDrivesGridAsync(DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.DrivesGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = DriveRows(recs);
        var before = d.DrivesGridHash;
        var gridRows = rows.Select(DrivesGrid.ToTopdesk).ToList();
        var hash = DrivesGrid.Hash(fieldId, rows);
        if (hash == d.DrivesGridHash || (rows.Count == 0 && d.DrivesGridHash is null)) return;
        var ok = await ctx.Actions.RunListAsync(new PlannedAction(
                WriteKind.TopdeskDrivesGrid, d.TopdeskAssetId,
                $"Drives of {d.TopdeskName}: {rows.Count}",
                ListBefore(before), GridChange.Rows(rows), GridReason(d, fieldId, before, "the drives changed", ctx), d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                return await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, gridRows, DrivesGrid.RowKey, ct);
            },
            DrivesGrid.RowKey, PendingSlot.Device(d.Id, "drives"), ct);
        if (!ok) return;
        d.DrivesGridHash = hash; // only when really written
        await SettleAsync(d, fieldId, before, gridRows, DrivesGrid.RowKey, ctx, ct);
    }

    /// <summary>
    /// The grid on the asset that lists the local accounts of the device, from the push agent's accounts and access.
    /// Written only when an account, its rights or its password settings change; the last logon is not in it.
    /// </summary>
    private static async Task ReconcileAccountsGridAsync(DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.AccountsGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = AccountRows(recs);
        var before = d.AccountsGridHash;
        var gridRows = rows.Select(AccountsGrid.ToTopdesk).ToList();
        var hash = AccountsGrid.Hash(fieldId, rows);
        if (hash == d.AccountsGridHash || (rows.Count == 0 && d.AccountsGridHash is null)) return;
        var ok = await ctx.Actions.RunListAsync(new PlannedAction(
                WriteKind.TopdeskAccountsGrid, d.TopdeskAssetId,
                $"Local accounts of {d.TopdeskName}: {rows.Count}",
                ListBefore(before), GridChange.Rows(rows), GridReason(d, fieldId, before, "the local accounts changed", ctx), d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                return await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, gridRows, AccountsGrid.RowKey, ct);
            },
            AccountsGrid.RowKey, PendingSlot.Device(d.Id, "accounts"), ct);
        if (!ok) return;
        d.AccountsGridHash = hash; // only when really written
        await SettleAsync(d, fieldId, before, gridRows, AccountsGrid.RowKey, ctx, ct);
    }

    /// <summary>The "before" of a list until it is written (<see cref="ActionDispatcher.RunListAsync"/>): nothing when TopFeed never wrote it.</summary>
    private static string? ListBefore(string? writtenHash) => writtenHash is null ? null : GridChange.NotRead;

    /// <summary>
    /// Why a grid is written: someone changed it in TOPdesk (<see cref="CheckGridsAsync"/>), its columns changed there
    /// (<see cref="GridColumnWatch"/>), or its rows did.
    /// </summary>
    private static string GridReason(DeviceEntity d, string fieldId, string? before, string rowsChanged, ProcessContext ctx) =>
        before == "" ? ctx.GridDifferences.GetValueOrDefault((d.Id, fieldId)) ?? "the list was changed in TOPdesk" :
        d.DirtyReason is { } r && r.StartsWith("the columns of the TOPdesk grid", StringComparison.Ordinal) && r.Contains($"'{fieldId.Trim()}'", StringComparison.Ordinal) ? r : rowsChanged;

    /// <summary>Hypervisor (parent) → VM (child) link from vCenter placement, debounced (spec 16.3).</summary>
    private static async Task ReconcileRelationAsync(TopFeedDbContext db, DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        Dictionary<Guid, DeviceRelationEntity> relationsByDevice, ProcessContext ctx, CancellationToken ct)
    {
        var vm = recs.Where(r => r.Record.Source == SourceKind.VCenter && r.Record.ParentRecordId is not null && r.Entity.SupersededBy is null)
            .OrderByDescending(r => r.Entity.LastSeenAt).FirstOrDefault();
        if (vm.Record is null) return;

        relationsByDevice.TryGetValue(d.Id, out var rel);
        var cluster = vm.Record.Field(FieldKeys.Cluster);
        if (rel is null)
        {
            rel = new DeviceRelationEntity { ChildDeviceId = d.Id, PlacementSince = ctx.Now };
            db.Relations.Add(rel);
            relationsByDevice[d.Id] = rel;
        }
        if (rel.ParentHostRecordId != vm.Record.ParentRecordId)
        {
            rel.ParentHostRecordId = vm.Record.ParentRecordId;
            rel.PlacementSince = ctx.Now;
        }
        rel.Cluster = cluster;
        rel.UpdatedAt = ctx.Now;

        var hostRecord = await db.SourceRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.IntegrationId == vm.Entity.IntegrationId && r.RecordId == vm.Record.ParentRecordId && !r.IsDeleted &&
                r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && r.SupersededBy == null, ct);
        rel.ParentDeviceId = hostRecord?.DeviceId;
        if (hostRecord?.DeviceId is null) return; // host not in TOPdesk yet: it is an unknown device itself
        var parent = await db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == hostRecord.DeviceId, ct);
        if (parent is null || parent.TopdeskReadAt == null || parent.TopdeskArchived || parent.IgnoreDynamicSync) return;

        var target = ctx.Rules.RelationTarget;
        // "No link" (stored as Cluster): a cluster is not an asset, only a field. Host mode links parent asset → VM asset.
        if (target == RelationTarget.Cluster) return;
        var desired = PlacementDebouncer.DesiredParent(new Placement(parent.TopdeskAssetId, cluster, rel.PlacementSince),
            rel.LinkedParentTopdeskId, ctx.Now, TimeSpan.FromHours(ctx.Rules.PlacementStableHours), RelationTarget.Host);
        if (desired is null) return;

        var old = rel.LinkedParentTopdeskId;
        var ok = await ctx.Actions.RunAsync(new PlannedAction(
                WriteKind.TopdeskRelation, d.TopdeskAssetId,
                $"Link {d.TopdeskName} under hypervisor {parent.TopdeskName}", old, desired, "vCenter placement", d.Id, [vm.Entity.IntegrationId]),
            async () =>
            {
                await CheckTargetAsync(parent, ctx, ct);
                await CheckTargetAsync(d, ctx, ct);
                if (old is not null) await ctx.Topdesk.UnlinkAsync(old, d.TopdeskAssetId, ct);
                await ctx.Topdesk.LinkAsync(desired, d.TopdeskAssetId, ct);
            }, PendingSlot.Device(d.Id, "relation"), ct);
        if (ok) rel.LinkedParentTopdeskId = desired;
    }

    /// <summary>Effective software per device (spec 11.3), stored as device ↔ version rows.</summary>
    private static void UpdateSoftware(TopFeedDbContext db, DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> parsed,
        List<DeviceSoftwareEntity> current,
        ProductCatalog.ProductIndex products,
        Dictionary<(Guid ProductId, string VersionKey), SoftwareVersionEntity> versionsByKey,
        Dictionary<Guid, Guid> productByVersionId,
        Dictionary<Guid, SoftwareVersionEntity> versionById,
        Dictionary<Guid, SoftwareProductEntity> productById,
        MergePolicy policy, SoftwareRules rules, IReadOnlySet<string> integrationsInOutage, IReadOnlySet<string> softwareImportOff, DateTimeOffset now)
    {
        // What was known before this run: since when each product is on the device, and whose lists have been read already.
        var since = current.Where(c => productByVersionId.ContainsKey(c.VersionId)).GroupBy(c => productByVersionId[c.VersionId])
            .ToDictionary(g => g.Key, g => { var first = g.OrderBy(c => c.FirstReportedAt).ThenByDescending(c => c.AlreadyThere).First(); return (first.FirstReportedAt, first.AlreadyThere); });
        var listedBefore = current.SelectMany(c => InstallSources.Kinds(c.Source, c.OtherSources)).ToHashSet();
        var before = current.ToList();
        // Installations of a source that has no record on the device any more (unlinked, moved to another device, or
        // removed because the source no longer lists the machine) go at once: nobody reports them now. The hysteresis
        // below is for a source that still reports the device but left an installation out of its list.
        var sourcesOnDevice = parsed.Select(p => p.Record.Source.ToString()).ToHashSet();
        foreach (var orphan in current.Where(c => !sourcesOnDevice.Contains(c.Source)).ToList())
        {
            db.DeviceSoftware.Remove(orphan);
            current.Remove(orphan);
        }
        // The same for a source whose software import is switched off: no list will come from it again. The setting decides,
        // not whether the record has a list: a list that could not be read this time is missing as well, and the last one
        // stays on the record while the source is not read (integration disabled, or its reads fail).
        var switchedOff = parsed.GroupBy(p => p.Record.Source.ToString())
            .Where(g => g.All(p => softwareImportOff.Contains(p.Entity.IntegrationId))).Select(g => g.Key).ToHashSet();
        foreach (var dropped in current.Where(c => switchedOff.Contains(c.Source)).ToList())
        {
            db.DeviceSoftware.Remove(dropped);
            current.Remove(dropped);
            // What never got to TOPdesk is no loss there: without this the write review would count it as one.
            if (versionById.TryGetValue(dropped.VersionId, out var known) && known is { TopdeskAssetId: null, InstallCount: > 0 })
                db.Tracked(known).InstallCount--;
        }
        var withSw = parsed.Where(p => p.Record.Software is not null && !softwareImportOff.Contains(p.Entity.IntegrationId)
            && p.Entity.SupersededBy is null && !p.Entity.IsWeakLink && !p.Entity.IdentityUnstable).ToList();
        if (withSw.Count == 0 && parsed.Count > 0) return; // the sources left send no software list: keep what they reported
        var freshest = withSw.Select(p => p.Record.LastSeen).Max();
        // As for the fields: an outage never makes a report stale. The source is not read, so its report cannot be
        // newer, and its installations must not go because of that.
        var reports = withSw
            .Where(p => p.Record.Software!.IsComplete || p.Record.Software.Items.Count > 0)
            .Select(p => (p.Entity, Outage: integrationsInOutage.Contains(p.Entity.IntegrationId),
                Input: new SoftwareInput(p.Record.Source, p.Record.LastSeen, p.Record.Software!,
                    !integrationsInOutage.Contains(p.Entity.IntegrationId) &&
                    freshest is not null && p.Record.LastSeen is not null && freshest.Value - p.Record.LastSeen.Value > policy.TimeoutFor(p.Record.Source))))
            .ToList();
        var inputs = reports.Select(r => r.Input).ToList();
        // An incomplete empty report must not wipe existing installations (SourceRecord.SoftwareReport contract).
        if (inputs.Count == 0 && parsed.Count > 0) return;
        var installs = EffectiveSoftwareCalculator.Calculate(inputs, rules);
        var rowsByVersion = current.ToDictionary(c => c.VersionId);

        var keep = new HashSet<Guid>();
        var keptProducts = new HashSet<Guid>();
        HashSet<Guid>? reported = null;
        // The product this one was until now, when only its name changed (a name given on the Software catalog page, or a
        // rule for names): same publisher and version, and not reported under the name before any more.
        (DateTimeOffset FirstReportedAt, bool AlreadyThere)? Renamed(SoftwareProductEntity product, string version)
        {
            reported ??= installs.Select(i => ProductCatalog.TryFind(products, i.Product, out var p) ? p.Id : Guid.Empty).ToHashSet();
            var was = before.Where(c => versionById.TryGetValue(c.VersionId, out var v) && !reported.Contains(v.ProductId)
                && SoftwareNormalizer.VersionKey(v.Version) == SoftwareNormalizer.VersionKey(version)
                && SoftwareNormalizer.PublisherKey(productById.GetValueOrDefault(v.ProductId)?.Publisher) == SoftwareNormalizer.PublisherKey(product.Publisher)).ToList();
            return was.Count == 1 && since.TryGetValue(productByVersionId[was[0].VersionId], out var known) ? known : null;
        }
        foreach (var i in installs)
        {
            if (!ProductCatalog.TryFind(products, i.Product, out var product))
            {
                product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = i.Product.Key, DisplayName = i.Product.DisplayName, Publisher = i.Product.Publisher, CreatedAt = now };
                db.SoftwareProducts.Add(product);
                ProductCatalog.Add(products, product);
                productById[product.Id] = product;
            }
            else ProductCatalog.Refresh(db, product, i.Product);
            if (product.Excluded) continue;
            var versionKey = (product.Id, SoftwareNormalizer.VersionKey(i.Version));
            if (!versionsByKey.TryGetValue(versionKey, out var version))
            {
                version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = i.Version, CreatedAt = now };
                db.SoftwareVersions.Add(version);
                versionsByKey[versionKey] = version;
                productByVersionId[version.Id] = product.Id;
                versionById[version.Id] = version;
            }
            var known = version.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (i.Sources.Select(s => s.ToString()).Except(known).ToList() is { Count: > 0 } more)
                db.Tracked(version).SourcesCsv = string.Join(',', known.Concat(more));
            // Two keys of one product (the agent's MSI code, a name) lead to the same version.
            var again = !keep.Add(version.Id);
            keptProducts.Add(product.Id);
            if (!rowsByVersion.TryGetValue(version.Id, out var row))
            {
                // The first list of a device or of a source says nothing about when its software was installed.
                var updated = since.TryGetValue(product.Id, out var first);
                var renamed = updated ? null : Renamed(product, i.Version);
                var (at, already) = updated ? first : renamed ?? (i.LastSeen < now ? i.LastSeen.Value : now, !i.Sources.Any(listedBefore.Contains));
                row = new DeviceSoftwareEntity { DeviceId = d.Id, VersionId = version.Id, FirstReportedAt = at, AlreadyThere = already, VersionAlreadyThere = !updated && already || renamed is not null };
                db.DeviceSoftware.Add(row);
                current.Add(row);
                rowsByVersion[version.Id] = row;
            }
            (row.Source, row.OtherSources) = InstallSources.Store(again ? InstallSources.Kinds(row.Source, row.OtherSources).Concat(i.Sources) : i.Sources);
            // The day of the source that is named, else of another.
            row.InstalledOn = !again ? i.InstalledOn : row.Source == i.Source.ToString() ? i.InstalledOn ?? row.InstalledOn : row.InstalledOn ?? i.InstalledOn;
            row.LastSeenAt = again && (i.LastSeen is null || row.LastSeenAt > i.LastSeen) ? row.LastSeenAt : i.LastSeen;
            row.MissingSince = null;
            row.MissingCount = 0;
        }

        // Only advance missing-software hysteresis when at least one non-stale source that is being read delivered a
        // complete software list (or all sources were unlinked from the device).
        var complete = reports.Where(r => !r.Outage && !r.Input.IsStale && r.Input.Report.IsComplete).ToList();
        if (parsed.Count > 0 && complete.Count == 0) return;
        // The newest of these reports. A device is merged far more often than its sources report (the daily re-merge,
        // a change in another source), so a merge alone is no second report: only a report made after the installation
        // was first missed counts as one.
        var reportedAt = complete.Count == 0 ? (DateTimeOffset?)null : complete.Max(r => r.Input.LastSeen ?? r.Entity.LastReceivedAt);
        // A second report must come from the source that reported the installation: a complete list of another source
        // says nothing about what this one would list. Only when the source has no current report on the device (its
        // record is gone, or stale and so no longer counted) do the remaining sources decide.
        DateTimeOffset? ReportedBy(string source)
        {
            var own = reports.Where(r => r.Input.Source.ToString() == source && !r.Input.IsStale).ToList();
            if (own.Count == 0) return reportedAt;
            var full = own.Where(r => !r.Outage && r.Input.Report.IsComplete).ToList();
            return full.Count == 0 ? DateTimeOffset.MinValue : full.Max(r => r.Input.LastSeen ?? r.Entity.LastReceivedAt);
        }
        var sourcesInOutage = reports.Where(r => r.Outage).Select(r => r.Input.Source.ToString()).ToHashSet();

        // Hysteresis: remove a missing install only after >= 2 reports in a row and >= 7 days,
        // unless another version of the same product is present now (upgrade: move at once).
        var missing = current.Where(c => !keep.Contains(c.VersionId)).ToList();
        if (missing.Count == 0) return;
        foreach (var gone in missing)
        {
            var upgraded = productByVersionId.TryGetValue(gone.VersionId, out var pid) && keptProducts.Contains(pid);
            // Last reported by a source that is down: nobody can say whether it is still installed.
            if (!upgraded && sourcesInOutage.Contains(gone.Source)) continue;
            if (gone.MissingSince is null)
            {
                // Not before the report that missed it (a source clock ahead of ours): that report must not count again.
                gone.MissingSince = reportedAt > now ? reportedAt : now;
                gone.MissingCount = 1;
            }
            else if (ReportedBy(gone.Source) is not { } at || at > gone.MissingSince) gone.MissingCount++;
            if (upgraded || InstallStatus.IsOver(gone.MissingSince.Value, gone.MissingCount, now))
            {
                db.DeviceSoftware.Remove(gone);
                current.Remove(gone);
            }
        }
    }
}
