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

public sealed record TopdeskReadStats(int Assets, int New, int Changed);

/// <summary>Reads hardware assets from TOPdesk; devices exist only as counterparts of TOPdesk assets (spec 3.1).</summary>
public static class TopdeskReader
{
    /// <summary>jsonb does not keep key order or whitespace, so compare content, not strings.</summary>
    private static bool SameFields(string? storedJson, IReadOnlyDictionary<string, string?> current)
    {
        if (storedJson is null) return false;
        var stored = Json.Read<Dictionary<string, string?>>(storedJson);
        return stored.Count == current.Count && current.All(kv => stored.TryGetValue(kv.Key, out var v) && v == kv.Value);
    }

    public static async Task<(TopdeskReadStats Stats, string? SoftwareTemplateId)> ReadAsync(
        TopFeedDbContext db, ITopdeskClient client, TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct)
    {
        var templates = await client.GetTemplatesAsync(ct);
        TopdeskTemplate? Resolve(string? reference) => string.IsNullOrWhiteSpace(reference) ? null
            : templates.FirstOrDefault(x => x.Id == reference) ?? templates.FirstOrDefault(x => string.Equals(x.Name, reference, StringComparison.OrdinalIgnoreCase));
        // TOPdesk template ID → mapping template. Two mapping templates on the same TOPdesk template: the first wins.
        var hardware = new Dictionary<string, AssetTemplate>();
        foreach (var t in mapping.HardwareTemplates)
            if (Resolve(t.Reference) is { } td) hardware.TryAdd(td.Id, t);
        var softwareId = Resolve(mapping.SoftwareTemplate)?.Id;

        var existing = await db.Devices.ToDictionaryAsync(d => d.TopdeskAssetId, ct);
        int count = 0, created = 0, changed = 0;
        await foreach (var a in client.GetAssetsAsync(hardware.Keys, null, ct))
        {
            count++;
            var fieldsJson = Json.Write(a.Fields);
            if (!existing.TryGetValue(a.Id, out var d))
            {
                d = new DeviceEntity { Id = Guid.CreateVersion7(), TopdeskAssetId = a.Id, CreatedAt = now, Dirty = true, DirtyReason = "new TOPdesk asset" };
                db.Devices.Add(d);
                existing[a.Id] = d;
                created++;
            }
            else if (!SameFields(d.TopdeskFieldsJson, a.Fields) || d.TopdeskStatus != a.Status || d.TopdeskArchived != a.Archived || d.TopdeskName != a.Name)
            {
                d.Dirty = true;
                d.DirtyReason = "TOPdesk asset changed";
                if (d.TopdeskStatus != a.Status || d.TopdeskArchived != a.Archived) d.TopdeskStatusChangedAt = now;
                changed++;
            }
            d.TopdeskName = a.Name;
            d.TopdeskTemplateId = a.TemplateId;
            var template = hardware.GetValueOrDefault(a.TemplateId);
            if (d.TemplateKey != template?.Key)
            {
                d.Dirty = true;
                d.DirtyReason ??= "template changed";
            }
            d.TemplateKind = (template?.Kind ?? TemplateKind.Computer).ToString();
            d.TemplateKey = template?.Key;
            d.TopdeskStatus = a.Status;
            d.TopdeskArchived = a.Archived;
            d.TopdeskFieldsJson = fieldsJson;
            d.IgnoreDynamicSync = IsTrue(a.Fields.GetValueOrDefault(mapping.IgnoreFieldId));
            d.SuppressAlertsUntil = LocalTime.ParseDate(a.Fields.GetValueOrDefault(mapping.SuppressAlertsFieldId));
            d.TopdeskReadAt = now;
            d.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);

        // New assets may match previously unlinked records.
        if (created > 0 || changed > 0)
            await db.SourceRecords.Where(r => r.DeviceId == null && !r.IsDeleted).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        return (new TopdeskReadStats(count, created, changed), softwareId);
    }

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
}

/// <summary>Merges dirty devices and reconciles their fields, software and hypervisor relation with TOPdesk.</summary>
public sealed class DeviceProcessor
{
    public async Task<int> ProcessDirtyAsync(TopFeedDbContext db, ProcessContext ctx, CancellationToken ct)
    {
        var dirty = await db.Devices.Where(d => d.Dirty).ToListAsync(ct);
        if (dirty.Count == 0) return 0;
        var ids = dirty.Select(d => d.Id).ToList();
        var records = await db.SourceRecords.Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted).ToListAsync(ct);
        var byDevice = records.GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var merger = new FieldMerger(ctx.Rules.ToMergePolicy());
        var softwareRules = ctx.Rules.ToSoftwareRules();
        var mergePolicy = ctx.Rules.ToMergePolicy();

        foreach (var d in dirty)
        {
            var recs = byDevice.GetValueOrDefault(d.Id) ?? [];
            var parsed = recs.Select(r => (Entity: r, Record: Json.Read<SourceRecord>(r.NormalizedJson))).ToList();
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
            d.DeviceClass = cls.Template switch
            {
                TemplateKind.Phone or TemplateKind.Tablet => nameof(DeviceClass.Mobile),
                TemplateKind.Server => nameof(DeviceClass.Server),
                _ when vdi is not null => nameof(DeviceClass.VdiPersistent),
                _ => cls.ServerType == ServerType.Virtual ? nameof(DeviceClass.Virtual) : nameof(DeviceClass.Physical),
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
            if (d.IgnoreDynamicSync || d.TopdeskArchived) d.ManualConflictsJson = null;
            else
            {
                await ReconcileFieldsAsync(db, d, merged, causing, ctx, ct);
                await ReconcileRelationAsync(db, d, parsed.Select(p => (p.Entity, p.Record)).ToList(), ctx, ct);
                await ReconcileSourcesGridAsync(d, parsed.Select(p => (p.Entity, p.Record)).ToList(), causing, ctx, ct);
            }
            await UpdateSoftwareAsync(db, d, parsed, mergePolicy, softwareRules, ctx.Now, ct);
            d.Dirty = false;
            d.DirtyReason = null;
            d.UpdatedAt = ctx.Now;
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

    private static async Task ReconcileFieldsAsync(TopFeedDbContext db, DeviceEntity d, MergedDevice merged, IReadOnlyList<string> causing, ProcessContext ctx, CancellationToken ct)
    {
        d.ManualConflictsJson = null;
        if (!Enum.TryParse<TemplateKind>(d.TemplateKind, out var kind) || ctx.Mapping.For(d.TemplateKey, kind) is not { } template) return;
        var mappings = template.Fields;
        var current = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? new();
        var pushed = await db.PushedState.Where(p => p.TopdeskAssetId == d.TopdeskAssetId).ToDictionaryAsync(p => p.FieldId, ct);
        var diff = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings);
        d.ManualConflictsJson = diff.Conflicts.Count > 0 ? Json.Write(diff.Conflicts) : null;
        if (diff.IsEmpty) return;

        var live = !ctx.Actions.IsDry(WriteKind.TopdeskFieldUpdate, causing);
        if (live)
        {
            // Live check right before writing: ignore flag and current values (spec 5.9, 7.2).
            var asset = await ctx.Topdesk.GetAssetAsync(d.TopdeskAssetId, ct);
            if (asset is null || TopdeskReader.IsTrue(asset.Fields.GetValueOrDefault(ctx.Mapping.IgnoreFieldId))) return;
            current = asset.Fields.ToDictionary(kv => kv.Key, kv => kv.Value);
            diff = TopdeskDiff.Compute(merged, current, pushed.ToDictionary(kv => kv.Key, kv => kv.Value.Value), mappings);
            d.ManualConflictsJson = diff.Conflicts.Count > 0 ? Json.Write(diff.Conflicts) : null;
            if (diff.IsEmpty) return;
        }

        var payload = diff.Changes.ToDictionary(c => c.TopdeskFieldId, c => (string?)c.NewValue);
        var ok = await ctx.Actions.RunAsync(new PlannedAction(
                WriteKind.TopdeskFieldUpdate, d.TopdeskAssetId,
                $"Update {d.TopdeskName}: {string.Join(", ", diff.Changes.Select(c => c.FieldKey))}",
                Json.Write(diff.Changes.ToDictionary(c => c.TopdeskFieldId, c => c.CurrentValue)),
                Json.Write(payload),
                string.Join("; ", diff.Changes.Select(c => $"{c.FieldKey}: {c.Reason}")),
                d.Id, causing),
            () => ctx.Topdesk.UpdateAssetAsync(d.TopdeskAssetId, payload, ct), PendingSlot.Device(d.Id, "fields"));
        if (!ok) return;
        foreach (var c in diff.Changes)
        {
            if (pushed.TryGetValue(c.TopdeskFieldId, out var p)) { p.Value = c.NewValue; p.PushedAt = ctx.Now; }
            else db.PushedState.Add(new TopdeskPushedStateEntity { TopdeskAssetId = d.TopdeskAssetId, FieldId = c.TopdeskFieldId, Value = c.NewValue, PushedAt = ctx.Now });
            current[c.TopdeskFieldId] = c.NewValue;
        }
        d.TopdeskFieldsJson = Json.Write(current);
    }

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
            () => ctx.Topdesk.SetGridAsync(d.TopdeskAssetId, fieldId, rows.Select(SourcesGridBuilder.ToTopdesk).ToList(), ct),
            PendingSlot.Device(d.Id, "sources"));
        if (ok) d.SourcesGridHash = hash; // only when really written
    }

    /// <summary>Hypervisor (parent) → VM (child) link from vCenter placement, debounced (spec 16.3).</summary>
    private static async Task ReconcileRelationAsync(TopFeedDbContext db, DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> recs, ProcessContext ctx, CancellationToken ct)
    {
        var vm = recs.Where(r => r.Record.Source == SourceKind.VCenter && r.Record.ParentRecordId is not null && r.Entity.SupersededBy is null)
            .OrderByDescending(r => r.Entity.LastSeenAt).FirstOrDefault();
        if (vm.Record is null) return;

        var rel = await db.Relations.FirstOrDefaultAsync(x => x.ChildDeviceId == d.Id, ct);
        var cluster = vm.Record.Field(FieldKeys.Cluster);
        if (rel is null)
        {
            rel = new DeviceRelationEntity { ChildDeviceId = d.Id, PlacementSince = ctx.Now };
            db.Relations.Add(rel);
        }
        if (rel.ParentHostRecordId != vm.Record.ParentRecordId)
        {
            rel.ParentHostRecordId = vm.Record.ParentRecordId;
            rel.PlacementSince = ctx.Now;
        }
        rel.Cluster = cluster;
        rel.UpdatedAt = ctx.Now;

        var hostRecord = await db.SourceRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.IntegrationId == vm.Entity.IntegrationId && r.RecordId == vm.Record.ParentRecordId && !r.IsDeleted, ct);
        rel.ParentDeviceId = hostRecord?.DeviceId;
        if (hostRecord?.DeviceId is null) return; // host not in TOPdesk yet: it is an unknown device itself
        var parent = await db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == hostRecord.DeviceId, ct);
        if (parent is null) return;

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
                if (old is not null) await ctx.Topdesk.UnlinkAsync(old, d.TopdeskAssetId, ct);
                await ctx.Topdesk.LinkAsync(desired, d.TopdeskAssetId, ct);
            }, PendingSlot.Device(d.Id, "relation"));
        if (ok) rel.LinkedParentTopdeskId = desired;
    }

    /// <summary>Effective software per device (spec 11.3), stored as device ↔ version rows.</summary>
    private static async Task UpdateSoftwareAsync(TopFeedDbContext db, DeviceEntity d, List<(SourceRecordEntity Entity, SourceRecord Record)> parsed,
        MergePolicy policy, SoftwareRules rules, DateTimeOffset now, CancellationToken ct)
    {
        var current = await db.DeviceSoftware.Where(s => s.DeviceId == d.Id).ToListAsync(ct);
        var withSw = parsed.Where(p => p.Record.Software is not null && p.Entity.SupersededBy is null && !p.Entity.IsWeakLink && !p.Entity.IdentityUnstable).ToList();
        if (withSw.Count == 0 && parsed.Count > 0) return; // no software data at all: keep what we have
        var freshest = withSw.Select(p => p.Record.LastSeen).Max();
        var inputs = withSw
            .Where(p => p.Record.Software!.IsComplete || p.Record.Software.Items.Count > 0)
            .Select(p => new SoftwareInput(p.Record.Source, p.Record.LastSeen, p.Record.Software!,
                freshest is not null && p.Record.LastSeen is not null && freshest.Value - p.Record.LastSeen.Value > policy.TimeoutFor(p.Record.Source)))
            .ToList();
        var installs = EffectiveSoftwareCalculator.Calculate(inputs, rules);

        var keep = new HashSet<Guid>();
        foreach (var i in installs)
        {
            var product = db.SoftwareProducts.Local.FirstOrDefault(p => p.ProductKey == i.Product.Key)
                          ?? await db.SoftwareProducts.FirstOrDefaultAsync(p => p.ProductKey == i.Product.Key, ct);
            if (product is null)
            {
                product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = i.Product.Key, DisplayName = i.Product.DisplayName, Publisher = i.Product.Publisher, CreatedAt = now };
                db.SoftwareProducts.Add(product);
            }
            if (product.Excluded) continue;
            var version = db.SoftwareVersions.Local.FirstOrDefault(v => v.ProductId == product.Id && v.Version == i.Version)
                          ?? await db.SoftwareVersions.FirstOrDefaultAsync(v => v.ProductId == product.Id && v.Version == i.Version, ct);
            if (version is null)
            {
                version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = i.Version, CreatedAt = now };
                db.SoftwareVersions.Add(version);
            }
            var src = i.Source.ToString();
            if (!version.SourcesCsv.Split(',').Contains(src)) version.SourcesCsv = string.Join(',', version.SourcesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries).Append(src));
            keep.Add(version.Id);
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

        // Hysteresis: remove a missing install only after >= 2 reports in a row and >= 7 days,
        // unless another version of the same product is present now (upgrade: move at once).
        var missing = current.Where(c => !keep.Contains(c.VersionId)).ToList();
        if (missing.Count == 0) return;
        var keptProducts = await db.SoftwareVersions.Where(v => keep.Contains(v.Id)).Select(v => v.ProductId).ToListAsync(ct);
        keptProducts.AddRange(db.SoftwareVersions.Local.Where(v => keep.Contains(v.Id)).Select(v => v.ProductId));
        var missingIds = missing.Select(m => m.VersionId).ToList();
        var productOf = await db.SoftwareVersions.Where(v => missingIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.ProductId, ct);
        foreach (var gone in missing)
        {
            var upgraded = productOf.TryGetValue(gone.VersionId, out var pid) && keptProducts.Contains(pid);
            gone.MissingSince ??= now;
            gone.MissingCount++;
            if (upgraded || (gone.MissingCount >= 2 && now - gone.MissingSince.Value >= TimeSpan.FromDays(7)))
                db.DeviceSoftware.Remove(gone);
        }
    }
}
