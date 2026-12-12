using TopFeed.Core.Classification;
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

namespace TopFeed.Infrastructure.Sync;

public sealed record TopdeskReadStats(int Assets, int New, int Changed, int? Delta = null, int Absent = 0);

/// <summary>Reads hardware assets from TOPdesk; devices exist only as counterparts of TOPdesk assets (spec 3.1).</summary>
public static class TopdeskReader
{
    private sealed record ReadCursor(string Scope, DateTimeOffset Full, DateTimeOffset Last);

    /// <summary>jsonb does not keep key order or whitespace, so compare content, not strings.</summary>
    private static bool SameFields(string? storedJson, IReadOnlyDictionary<string, string?> current)
    {
        if (storedJson is null) return false;
        var stored = Json.Read<Dictionary<string, string?>>(storedJson);
        return stored.Count == current.Count && current.All(kv => stored.TryGetValue(kv.Key, out var v) && v == kv.Value);
    }

    public static async Task<(TopdeskReadStats Stats, string? SoftwareTemplateId)> ReadAsync(
        TopFeedDbContext db, ITopdeskClient client, TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct,
        string? incrementalTarget = null, bool scheduled = false, int absentPercent = 20)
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
        const string cursorKey = "topdesk_read_cursor";
        var state = await db.Settings.SingleOrDefaultAsync(s => s.Key == cursorKey, ct);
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
        int count = 0, created = 0, changed = 0;
        var absent = since == null ? existing.Values.Where(d => d.TopdeskReadAt != null).Select(d => d.TopdeskAssetId).ToHashSet() : [];
        // Assets whose template is still mapped are expected in a full read; the others left the scope with their template.
        bool Mapped(DeviceEntity d) => d.TopdeskTemplateId is { } t && hardware.ContainsKey(t);
        var expected = since == null ? existing.Values.Count(d => d.TopdeskReadAt != null && Mapped(d)) : 0;
        var seenAssets = new List<Guid>();
        var restored = new List<Guid>();
        if (since == null)
        {
            await foreach (var asset in client.GetAssetsAsync(hardware.Keys, null, ct)) ReadAsset(asset);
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
                d = new DeviceEntity { Id = Guid.CreateVersion7(), TopdeskAssetId = a.Id, CreatedAt = now, Dirty = true, DirtyReason = "new TOPdesk asset" };
                db.Devices.Add(d);
                existing[a.Id] = d;
                created++;
            }
            else if (d!.TopdeskReadAt == null || !SameFields(d.TopdeskFieldsJson, a.Fields) || d.TopdeskStatus != a.Status || d.TopdeskArchived != a.Archived || d.TopdeskName != a.Name)
            {
                d.Dirty = true;
                if (d.TopdeskReadAt == null) restored.Add(d.Id);
                d.DirtyReason = "TOPdesk asset changed";
                if (d.TopdeskStatus != a.Status || d.TopdeskArchived != a.Archived) d.TopdeskStatusChangedAt = now;
                changed++;
                assetChanged = true;
            }
            var template = hardware.GetValueOrDefault(a.TemplateId);
            // The type of a template can be changed on the mapping page while key and TOPdesk template stay the same.
            var kindChanged = d!.TemplateKind != (template?.Kind ?? TemplateKind.Computer).ToString();
            var templateChanged = d.TemplateKey != template?.Key || d.TopdeskTemplateId != a.TemplateId || kindChanged;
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
                d.TemplateKind = (template?.Kind ?? TemplateKind.Computer).ToString();
                d.TemplateKey = template?.Key;
                d.TopdeskStatus = a.Status;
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
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (scope != null)
        {
            if (state == null) db.Settings.Add(state = new SettingEntity { Key = cursorKey });
            state.ValueJson = Json.Write(new ReadCursor(scope, since == null ? now : cursor!.Full, now));
            state.UpdatedAt = now;
        }
        else if (state != null) db.Settings.Remove(state);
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
            await db.SourceRecords.Where(r => r.DeviceId != null && gone.Contains(r.DeviceId.Value) && !r.IsDeleted)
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
                    .SetProperty(r => r.NeedsMatch, true), ct);
        }
        await SaveOptionsAsync(db, options, now, ct);
        await db.SaveChangesAsync(ct);
        if (seenAssets.Count > 0)
            await db.Devices.Where(d => seenAssets.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskReadAt, now), ct);

        // New assets may match previously unlinked records.
        if (created > 0 || changed > 0)
            await db.SourceRecords.Where(r => r.DeviceId == null && !r.IsDeleted).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        if (restored.Count > 0)
            await db.SourceRecords.Where(r => r.DeviceId != null && restored.Contains(r.DeviceId.Value) && !r.IsDeleted)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        await tx.CommitAsync(ct);
        var total = since == null ? count : await db.Devices.CountAsync(d => d.TopdeskReadAt != null, ct);
        return (new TopdeskReadStats(total, created, changed, since == null ? null : count, absent.Count), softwareId);
    }

    /// <summary>Adds new options and renames changed ones; options no longer seen are kept (they may still be valid).</summary>
    private static async Task SaveOptionsAsync(TopFeedDbContext db, Dictionary<(string Field, string Id), string> seen, DateTimeOffset now, CancellationToken ct)
    {
        if (seen.Count == 0) return;
        var stored = await db.TopdeskOptions.ToDictionaryAsync(o => (o.FieldId, o.OptionId), ct);
        foreach (var ((field, id), name) in seen)
        {
            if (field.Length > 200 || id.Length > 200) continue;
            var clean = name.Length > 500 ? name[..500] : name;
            if (!stored.TryGetValue((field, id), out var o))
                db.TopdeskOptions.Add(new TopdeskOptionEntity { FieldId = field, OptionId = id, Name = clean, SeenAt = now });
            else if (o.Name != clean) { o.Name = clean; o.SeenAt = now; }
        }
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
    /// <summary>Name and base URL per integration ID, for the sources grid.</summary>
    public IReadOnlyDictionary<string, (string Name, string? BaseUrl)> Integrations { get; init; } = new Dictionary<string, (string, string?)>();

    /// <summary>Known options of TOPdesk dropdown fields, per field ID.</summary>
    public IReadOnlyDictionary<string, List<(string Id, string Name)>> DropdownOptions { get; init; } = new Dictionary<string, List<(string, string)>>();
}

/// <summary>Merges dirty devices and reconciles their fields, software and hypervisor relation with TOPdesk.</summary>
public sealed class DeviceProcessor
{
    public async Task<int> ProcessDirtyAsync(TopFeedDbContext db, ProcessContext ctx, CancellationToken ct)
    {
        var dirty = await db.Devices.Where(d => d.Dirty && d.TopdeskReadAt != null).ToListAsync(ct);
        if (dirty.Count == 0) return 0;
        var ids = dirty.Select(d => d.Id).ToList();
        var assetIds = dirty.Select(d => d.TopdeskAssetId).ToList();
        var records = await db.SourceRecords.Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted).ToListAsync(ct);
        var byDevice = records.GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        // Preload per-device state and software catalogs to avoid N+1 queries and O(N²) ChangeTracker.Local scans.
        var pushedByAsset = (await db.PushedState.Where(p => assetIds.Contains(p.TopdeskAssetId)).ToListAsync(ct))
            .GroupBy(p => p.TopdeskAssetId).ToDictionary(g => g.Key, g => g.ToDictionary(p => p.FieldId));
        var relationsByDevice = await db.Relations.Where(r => ids.Contains(r.ChildDeviceId)).ToDictionaryAsync(r => r.ChildDeviceId, ct);
        var deviceSwByDevice = (await db.DeviceSoftware.Where(s => ids.Contains(s.DeviceId)).ToListAsync(ct))
            .GroupBy(s => s.DeviceId).ToDictionary(g => g.Key, g => g.ToList());
        var productsByKey = await db.SoftwareProducts.ToDictionaryAsync(p => p.ProductKey, ct);
        var versionsByKey = await db.SoftwareVersions.ToDictionaryAsync(v => (v.ProductId, v.Version), ct);
        var productByVersionId = versionsByKey.Values.ToDictionary(v => v.Id, v => v.ProductId);
        var merger = new FieldMerger(ctx.Rules.ToMergePolicy());
        var softwareRules = ctx.Rules.ToSoftwareRules();
        var mergePolicy = ctx.Rules.ToMergePolicy();

        foreach (var d in dirty)
        {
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
                var rec = Json.Read<SourceRecord>(r.NormalizedJson);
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
            // An asset in a server template that no source reports gets no guessed server type.
            if (cls.Template == TemplateKind.Server || d.TemplateKind == nameof(TemplateKind.Server) && recs.Count > 0)
            {
                // In a server template although the data look like a client: no sign of a VM or hypervisor, so bare metal.
                var why = cls.Template == TemplateKind.Server ? cls.Reason : "server template, no sign of a virtual machine or hypervisor";
                fields[FieldKeys.ServerType] = new(cls.ServerType == ServerType.Virtual ? "virtual" : "bare_metal", SourceKind.Topdesk, "classifier", ctx.Now, why);
                fields[FieldKeys.ServerRole] = new(cls.ServerRole == ServerRole.Hypervisor ? "hypervisor" : "os", SourceKind.Topdesk, "classifier", ctx.Now, why);
            }
            merged = merged with { Fields = fields };

            // Assignment rules: only a rule that holds flags a device, never the fallback by type.
            var sources = parsed.Where(p => p.Entity.SupersededBy is null).Select(p => p.Record.Source.ToString()).Distinct().ToList();
            var choice = TemplateAssignment.ForDevice(ctx.Mapping, merged, sources, cls);
            var wrong = choice is { ByRule: true, Template: { } target } && d.TemplateKey is not null && target.Key != d.TemplateKey;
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
            d.DeviceClass = cls.Template switch
            {
                TemplateKind.Phone or TemplateKind.Tablet => nameof(DeviceClass.Mobile),
                TemplateKind.Server => nameof(DeviceClass.Server),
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
            if (d.IgnoreDynamicSync || d.TopdeskArchived) d.ManualConflictsJson = null;
            else
            {
                var pushed = pushedByAsset.TryGetValue(d.TopdeskAssetId, out var pm) ? pm : pushedByAsset[d.TopdeskAssetId] = new();
                if (!await ReconcileFieldsAsync(db, d, merged, pushed, causing, ctx, ct))
                {
                    d.DirtyReason = "TOPdesk asset needs a fresh read";
                    continue;
                }
                await ReconcileRelationAsync(db, d, parsed, relationsByDevice, ctx, ct);
                await ReconcileSourcesGridAsync(d, parsed, causing, ctx, ct);
            }
            var currentSw = deviceSwByDevice.TryGetValue(d.Id, out var swList) ? swList : deviceSwByDevice[d.Id] = [];
            UpdateSoftware(db, d, parsed, currentSw, productsByKey, versionsByKey, productByVersionId, mergePolicy, softwareRules, ctx.Now);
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

    private static async Task<bool> ReconcileFieldsAsync(TopFeedDbContext db, DeviceEntity d, MergedDevice merged,
        Dictionary<string, TopdeskPushedStateEntity> pushed, IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        d.ManualConflictsJson = null;
        if (!Enum.TryParse<TemplateKind>(d.TemplateKind, out var kind) || ctx.Mapping.Template(d.TemplateKey) is not { } template) return false;
        // Dropdown fields take an option ID: translate the value by the mapping's translations or the option names.
        var mappings = template.Fields.Select(m => m.WithOptions(ctx.DropdownOptions.GetValueOrDefault(m.TopdeskFieldId))).ToList();
        var current = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? new();
        var diff = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings);
        d.ManualConflictsJson = diff.Conflicts.Count > 0 ? Json.Write(diff.Conflicts) : null;
        if (diff.IsEmpty) return true;

        if (diff.Changes.Any(c => c.FieldKey == FieldKeys.Serial && !string.IsNullOrWhiteSpace(c.CurrentValue)))
            ctx.Actions.RecordSerial(causing);
        var slot = PendingSlot.Device(d.Id, "fields");
        var payload = diff.Changes.ToDictionary(c => c.TopdeskFieldId, c => (string?)c.NewValue);
        var plan = new PlannedAction(
            WriteKind.TopdeskFieldUpdate, d.TopdeskAssetId,
            $"Update {d.TopdeskName}: {string.Join(", ", diff.Changes.Select(c => c.FieldKey))}",
            Json.Write(diff.Changes.ToDictionary(c => c.TopdeskFieldId, c => c.CurrentValue)),
            Json.Write(payload),
            string.Join("; ", diff.Changes.Select(c => $"{c.FieldKey}: {c.Reason}")),
            d.Id, causing);
        if (!ctx.Actions.IsDry(plan.Kind, causing))
        {
            TopdeskAsset? asset;
            try { asset = await ctx.Topdesk.GetAssetAsync(d.TopdeskAssetId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await ctx.Actions.RecordFailureAsync(plan, ex.Message, slot);
                return false;
            }
            if (asset == null || !CanWrite(d, asset, ctx))
            {
                await ctx.Actions.RecordFailureAsync(plan, "The asset is missing, archived, ignored or has changed template.", slot);
                return false;
            }
            current = asset.Fields.ToDictionary(kv => kv.Key, kv => kv.Value);
            var fresh = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings);
            d.ManualConflictsJson = fresh.Conflicts.Count > 0 ? Json.Write(fresh.Conflicts) : null;
            if (!diff.Changes.SequenceEqual(fresh.Changes))
            {
                await ctx.Actions.RecordFailureAsync(plan, "TOPdesk fields changed after the preview. Retrying after a fresh read.", slot);
                return false;
            }
        }

        var ok = await ctx.Actions.RunAsync(plan, () => ctx.Topdesk.UpdateAssetAsync(d.TopdeskAssetId, payload, ct), slot, ct);
        if (!ok) return true;
        foreach (var c in diff.Changes)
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
        return true;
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

    /// <summary>
    /// The grid on the asset that lists the systems the device is known to. Written only when the rows change, and only
    /// when a grid field is configured.
    /// </summary>
    private static async Task ReconcileSourcesGridAsync(DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs,
        IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        var fieldId = ctx.Mapping.SourcesGridFieldId;
        if (string.IsNullOrWhiteSpace(fieldId)) return;
        var rows = SourcesGridBuilder.Order(recs.Where(r => r.Entity.SupersededBy is null).Select(r =>
        {
            var info = ctx.Integrations.TryGetValue(r.Entity.IntegrationId, out var i) ? i : (Name: r.Entity.IntegrationId, BaseUrl: null);
            return SourcesGridBuilder.Row(r.Record, info.Name, info.BaseUrl, r.Entity.IsWeakLink, r.Entity.FirstSeenAt);
        }));
        var hash = SourcesGridBuilder.Hash(fieldId, rows);
        // Nothing written yet and nothing to write: leave the asset alone.
        if (hash == d.SourcesGridHash || (rows.Count == 0 && d.SourcesGridHash is null)) return;
        var ok = await ctx.Actions.RunAsync(new PlannedAction(
                WriteKind.TopdeskSourcesGrid, d.TopdeskAssetId,
                rows.Count == 0 ? $"Sources of {d.TopdeskName}: none" : $"Sources of {d.TopdeskName}: {string.Join(", ", rows.Select(r => r.Source).Distinct())}",
                null, Json.Write(rows), "the list of sources changed", d.Id, causing),
            async () =>
            {
                await CheckTargetAsync(d, ctx, ct);
                await ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, rows.Select(SourcesGridBuilder.ToTopdesk).ToList(), ct);
            },
            PendingSlot.Device(d.Id, "sources"), ct);
        if (ok) d.SourcesGridHash = hash; // only when really written
    }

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
        Dictionary<string, SoftwareProductEntity> productsByKey,
        Dictionary<(Guid ProductId, string Version), SoftwareVersionEntity> versionsByKey,
        Dictionary<Guid, Guid> productByVersionId,
        MergePolicy policy, SoftwareRules rules, DateTimeOffset now)
    {
        var withSw = parsed.Where(p => p.Record.Software is not null && p.Entity.SupersededBy is null && !p.Entity.IsWeakLink && !p.Entity.IdentityUnstable).ToList();
        if (withSw.Count == 0 && parsed.Count > 0) return; // no software data at all: keep what we have
        var freshest = withSw.Select(p => p.Record.LastSeen).Max();
        var inputs = withSw
            .Where(p => p.Record.Software!.IsComplete || p.Record.Software.Items.Count > 0)
            .Select(p => new SoftwareInput(p.Record.Source, p.Record.LastSeen, p.Record.Software!,
                freshest is not null && p.Record.LastSeen is not null && freshest.Value - p.Record.LastSeen.Value > policy.TimeoutFor(p.Record.Source)))
            .ToList();
        // An incomplete empty report must not wipe existing installations (SourceRecord.SoftwareReport contract).
        if (inputs.Count == 0 && parsed.Count > 0) return;
        var installs = EffectiveSoftwareCalculator.Calculate(inputs, rules);

        var keep = new HashSet<Guid>();
        var keptProducts = new HashSet<Guid>();
        foreach (var i in installs)
        {
            if (!productsByKey.TryGetValue(i.Product.Key, out var product))
            {
                product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = i.Product.Key, DisplayName = i.Product.DisplayName, Publisher = i.Product.Publisher, CreatedAt = now };
                db.SoftwareProducts.Add(product);
                productsByKey[i.Product.Key] = product;
            }
            if (product.Excluded) continue;
            if (!versionsByKey.TryGetValue((product.Id, i.Version), out var version))
            {
                version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = i.Version, CreatedAt = now };
                db.SoftwareVersions.Add(version);
                versionsByKey[(product.Id, i.Version)] = version;
                productByVersionId[version.Id] = product.Id;
            }
            var src = i.Source.ToString();
            if (!version.SourcesCsv.Split(',').Contains(src)) version.SourcesCsv = string.Join(',', version.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Append(src));
            keep.Add(version.Id);
            keptProducts.Add(product.Id);
            var row = current.FirstOrDefault(c => c.VersionId == version.Id);
            if (row is null)
            {
                row = new DeviceSoftwareEntity { DeviceId = d.Id, VersionId = version.Id };
                db.DeviceSoftware.Add(row);
                current.Add(row);
            }
            row.Source = src;
            row.LastSeenAt = i.LastSeen;
            row.MissingSince = null;
            row.MissingCount = 0;
        }

        // Only advance missing-software hysteresis when at least one non-stale source delivered a complete software list
        // (or all sources were unlinked from the device).
        if (parsed.Count > 0 && !inputs.Any(i => !i.IsStale && i.Report.IsComplete)) return;

        // Hysteresis: remove a missing install only after >= 2 reports in a row and >= 7 days,
        // unless another version of the same product is present now (upgrade: move at once).
        var missing = current.Where(c => !keep.Contains(c.VersionId)).ToList();
        if (missing.Count == 0) return;
        foreach (var gone in missing)
        {
            var upgraded = productByVersionId.TryGetValue(gone.VersionId, out var pid) && keptProducts.Contains(pid);
            gone.MissingSince ??= now;
            gone.MissingCount++;
            if (upgraded || (gone.MissingCount >= 2 && now - gone.MissingSince.Value >= TimeSpan.FromDays(7)))
            {
                db.DeviceSoftware.Remove(gone);
                current.Remove(gone);
            }
        }
    }
}
