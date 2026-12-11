using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record ResolutionResult(bool Ok, string Message);

/// <summary>
/// Manual match resolution from the admin UI (spec 5.10): bind, unbind, dismiss, shared MAC/serial handling and creating a
/// TOPdesk asset for an unknown device. Every change is written to <c>config_audit</c> (area "binding") and every TOPdesk
/// write goes through <see cref="ActionDispatcher"/>, so dry run is respected.
/// </summary>
public sealed class MatchResolutionService(
    IDbContextFactory<TopFeedDbContext> dbFactory,
    IntegrationStore integrations,
    SettingsStore settings,
    ITopdeskClientFactory topdeskFactory)
{
    public const string AuditArea = "binding";

    /// <summary>Binds a source record to a device (manual link, confidence 100). Closes an open candidate for the record.</summary>
    public async Task<ResolutionResult> BindAsync(Guid sourceRecordId, Guid deviceId, string user, string? note = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.SourceRecords.FirstOrDefaultAsync(x => x.Id == sourceRecordId, ct);
        if (r is null) return new(false, "Source record not found.");
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device is null) return new(false, "Device not found.");
        if (r.DeviceId == deviceId && r.MatchMethod == nameof(MatchMethod.Manual)) return new(true, "Already bound.");

        var now = DateTimeOffset.UtcNow;
        var oldDevice = r.DeviceId;
        var before = Describe(r);
        r.DeviceId = deviceId;
        r.MatchOutcome = nameof(MatchOutcome.Linked);
        r.MatchMethod = nameof(MatchMethod.Manual);
        r.MatchConfidence = 100;
        r.MatchReason = "manual bind" + (string.IsNullOrWhiteSpace(note) ? "" : ": " + note);
        r.IsWeakLink = false;
        r.ClusterId = null;
        r.BoundAt = now;
        r.BoundBy = user;
        r.ManualIdentityHash = MatchingService.IdentityOf(r);
        r.NeedsMatch = false;
        r.NeedsRevalidation = false;
        r.LastValidatedAt = now;

        await CloseCandidatesAsync(db, r.Id, "bound", user, now, ct);
        await MarkDirtyAsync(db, [oldDevice, deviceId], "manual bind", ct);
        Audit(db, user, $"{r.Source}:{r.RecordId}", before, $"bound to {device.TopdeskName} ({device.TopdeskAssetId})" + (note is null ? "" : $" note: {note}"), now);
        await db.SaveChangesAsync(ct);
        return new(true, $"Bound to {device.TopdeskName}. Fields are merged in the next run.");
    }

    /// <summary>
    /// Removes the link of a record. The record stays unlinked while its identity data (serial, IDs, MACs) is unchanged;
    /// after a change it goes through automatic matching again.
    /// </summary>
    public async Task<ResolutionResult> UnbindAsync(Guid sourceRecordId, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.SourceRecords.FirstOrDefaultAsync(x => x.Id == sourceRecordId, ct);
        if (r is null) return new(false, "Source record not found.");
        if (r.DeviceId is null) return new(true, "Record is not linked.");
        var now = DateTimeOffset.UtcNow;
        var oldDevice = r.DeviceId;
        var before = Describe(r);
        r.DeviceId = null;
        r.MatchOutcome = nameof(MatchOutcome.Unmatched);
        r.MatchMethod = null;
        r.MatchConfidence = null;
        r.MatchReason = "manually unlinked";
        r.IsWeakLink = false;
        r.SupersededBy = null;
        r.BoundAt = now;
        r.BoundBy = user;
        r.ManualIdentityHash = MatchingService.IdentityOf(r);
        r.NeedsMatch = false;
        // Records that were superseded by this one become current again.
        await db.SourceRecords.Where(x => x.SupersededBy == r.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SupersededBy, (Guid?)null), ct);
        await MarkDirtyAsync(db, [oldDevice], "manual unbind", ct);
        Audit(db, user, $"{r.Source}:{r.RecordId}", before, "unlinked", now);
        await db.SaveChangesAsync(ct);
        return new(true, "Record unlinked.");
    }

    /// <summary>Accepts a hostname candidate: binds the candidate's record to the proposed device.</summary>
    public async Task<ResolutionResult> AcceptCandidateAsync(Guid candidateId, Guid deviceId, string user, CancellationToken ct = default)
    {
        Guid recordId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var c = await db.MatchCandidates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == candidateId, ct);
            if (c is null) return new(false, "Candidate not found.");
            if (c.Status != "open") return new(false, $"Candidate is already {c.Status}.");
            recordId = c.SourceRecordEntityId;
        }
        return await BindAsync(recordId, deviceId, user, "candidate accepted", ct);
    }

    /// <summary>Dismisses (rejects) an open candidate or conflict. The record stays as it is.</summary>
    public async Task<ResolutionResult> DismissCandidateAsync(Guid candidateId, string user, string? note = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.MatchCandidates.FirstOrDefaultAsync(x => x.Id == candidateId, ct);
        if (c is null) return new(false, "Candidate not found.");
        if (c.Status != "open") return new(false, $"Candidate is already {c.Status}.");
        var now = DateTimeOffset.UtcNow;
        c.Status = "dismissed";
        c.ResolvedAt = now;
        c.ResolvedBy = user;
        var r = await db.SourceRecords.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.SourceRecordEntityId, ct);
        Audit(db, user, r is null ? c.Id.ToString() : $"{r.Source}:{r.RecordId}", $"{c.Outcome}: {c.Reason}", "dismissed" + (note is null ? "" : $" ({note})"), now);
        await db.SaveChangesAsync(ct);
        return new(true, "Dismissed.");
    }

    /// <summary>Clears the "shared" state of a MAC (spec 5.2 step 2: shared until cleared by an admin).</summary>
    public async Task<ResolutionResult> ClearSharedMacAsync(string mac, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MacEntries.Where(m => m.Mac == mac).ExecuteUpdateAsync(s => s.SetProperty(m => m.ClearedShared, true), ct);
        if (n == 0) return new(false, "MAC not found.");
        Audit(db, user, $"mac:{mac}", "shared", "cleared", DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return new(true, "MAC cleared.");
    }

    /// <summary>Marks a MAC as shared again (undo of a clear).</summary>
    public async Task<ResolutionResult> MarkMacSharedAsync(string mac, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MacEntries.Where(m => m.Mac == mac).ExecuteUpdateAsync(s => s.SetProperty(m => m.ClearedShared, false), ct);
        if (n == 0) return new(false, "MAC not found.");
        Audit(db, user, $"mac:{mac}", "cleared", "shared", DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return new(true, "MAC marked as shared.");
    }

    /// <summary>Adds a serial to the rules' serial blocklist (marks it as shared/dummy, it no longer links records).</summary>
    public async Task<ResolutionResult> MarkSerialSharedAsync(string serial, string user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) return new(false, "Serial is empty.");
        var rules = await settings.RulesAsync(ct);
        if (rules.ExtraSerialBlocklist.Contains(serial, StringComparer.OrdinalIgnoreCase)) return new(true, "Serial is already on the blocklist.");
        await settings.SetAsync(SettingKeys.Rules, rules with { ExtraSerialBlocklist = [.. rules.ExtraSerialBlocklist, serial.Trim()] }, user, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.SourceRecords.Where(r => r.Serial == serial).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        return new(true, "Serial added to the blocklist; affected records are re-matched in the next run.");
    }

    /// <summary>Template and fields proposed for a new TOPdesk asset of an unknown cluster (TOPdesk field ID → value).</summary>
    public async Task<(string Name, AssetTemplate? Template, Dictionary<string, string?> Fields)> ProposeAssetAsync(Guid clusterId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId, ct)
                ?? throw new InvalidOperationException("Unknown device not found.");
        var mapping = await settings.MappingAsync(ct);
        var template = SuggestedTemplate(mapping, c.SuggestedTemplate);
        var fields = await ProposeFieldsAsync(db, c, mapping, template, ct);
        var name = (c.Hostname ?? c.Serial ?? c.ClusterKey).ToUpperInvariant();
        return (name, template, fields);
    }

    /// <summary>Fields for a new asset in another template, from the records of the unknown device.</summary>
    public async Task<Dictionary<string, string?>> ProposeFieldsAsync(Guid clusterId, string? templateKey, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId, ct)
                ?? throw new InvalidOperationException("Unknown device not found.");
        var mapping = await settings.MappingAsync(ct);
        return await ProposeFieldsAsync(db, c, mapping, mapping.Template(templateKey), ct);
    }

    private static async Task<Dictionary<string, string?>> ProposeFieldsAsync(TopFeedDbContext db, UnknownClusterEntity c, TopdeskMappingConfig mapping,
        AssetTemplate? template, CancellationToken ct)
    {
        var records = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == c.Id && !r.IsDeleted).ToListAsync(ct);
        var parsed = records.Select(r => Json.Read<SourceRecord>(r.NormalizedJson)).ToList();
        string? First(string key) => parsed.Select(p => p.Field(key)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var fields = new Dictionary<string, string?>();
        foreach (var m in template?.Fields ?? [])
        {
            var v = m.FieldKey switch
            {
                FieldKeys.Serial => c.Serial ?? First(m.FieldKey),
                FieldKeys.Hostname => c.Hostname ?? First(m.FieldKey),
                _ => First(m.FieldKey),
            };
            if (!string.IsNullOrWhiteSpace(v)) fields[m.TopdeskFieldId] = v;
        }
        // Serial number and hostname are what later finds the asset again, so they are written even if not in the mapping.
        var kind = template?.Kind ?? TemplateKind.Computer;
        if (c.Serial is not null) fields.TryAdd(mapping.FieldId(template?.Key, kind, FieldKeys.Serial), c.Serial);
        if (c.Hostname is not null && kind is not (TemplateKind.Phone or TemplateKind.Tablet)) fields.TryAdd(mapping.FieldId(template?.Key, kind, FieldKeys.Hostname), c.Hostname);
        return fields;
    }

    /// <summary>The template stored as suggestion. Unknown devices from 0.2 hold a type ("Server (Virtual, Os)") instead of a key.</summary>
    public static AssetTemplate? SuggestedTemplate(TopdeskMappingConfig mapping, string? suggested)
    {
        if (mapping.Template(suggested) is { } t) return t;
        var head = suggested?.Split(' ', '(')[0];
        var kind = Enum.TryParse<TemplateKind>(head, true, out var k) && k != TemplateKind.Software ? k : TemplateKind.Computer;
        return mapping.FirstOfKind(kind) ?? mapping.HardwareTemplates.FirstOrDefault();
    }

    /// <summary>
    /// Creates a TOPdesk asset for an unknown cluster. Goes through <see cref="ActionDispatcher"/> (write kind
    /// <see cref="WriteKind.TopdeskAssetCreate"/>, caused by the cluster's integrations): in dry run it is only planned.
    /// When executed, the cluster's records are re-matched in the next run and link to the new asset by serial or hostname.
    /// </summary>
    public async Task<ResolutionResult> CreateAssetForClusterAsync(Guid clusterId, string templateKey, string name,
        IReadOnlyDictionary<string, string?> fields, string user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return new(false, "Name is required.");
        var configs = await integrations.GetConfigsAsync(ct);
        var tdCfg = configs.Active(IntegrationType.Topdesk);
        if (tdCfg is null) return new(false, "No enabled TOPdesk integration.");
        var mapping = await settings.MappingAsync(ct);
        var dryCfg = await settings.DryRunAsync(ct);
        var dry = dryCfg.ToSettings(configs.Where(c => c.DryRun).Select(c => c.Id));
        var client = topdeskFactory.Create(tdCfg);

        if (mapping.Template(templateKey) is not { } template) return new(false, "This template is not on the TOPdesk mapping page.");
        var templateRef = template.Reference;
        var templates = await client.GetTemplatesAsync(ct);
        var t = templates.FirstOrDefault(x => x.Id == templateRef) ?? templates.FirstOrDefault(x => string.Equals(x.Name, templateRef, StringComparison.OrdinalIgnoreCase));
        if (t is null) return new(false, $"TOPdesk template '{templateRef}' not found.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cluster = await db.UnknownClusters.FirstOrDefaultAsync(x => x.Id == clusterId, ct);
        if (cluster is null) return new(false, "Unknown device not found.");
        if (cluster.Resolved) return new(false, "Unknown device is already resolved.");
        var causing = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == clusterId).Select(r => r.IntegrationId).Distinct().ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var run = new SyncRunEntity { Id = Guid.CreateVersion7(), Job = "manual: create asset", StartedAt = now, DryRun = dry.Global, Status = "running" };
        db.SyncRuns.Add(run);
        var actions = new ActionDispatcher(db, dry, run.Id);
        var payload = fields.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        string? createdId = null;
        var executed = await actions.RunAsync(new PlannedAction(
                WriteKind.TopdeskAssetCreate, $"new {template.Name} asset",
                $"Create {template.Name} asset {name} for unknown device {cluster.Hostname ?? cluster.Serial ?? cluster.ClusterKey}",
                null, Json.Write(new { template = t.Name, name, fields = payload }), $"manual action by {user}", null, causing),
            async () => createdId = await client.CreateAssetAsync(t.Id, name.Trim(), payload, ct));

        run.FinishedAt = DateTimeOffset.UtcNow;
        run.Status = actions.Failed > 0 ? "failed" : "ok";
        run.Summary = executed ? $"Created TOPdesk asset {createdId}" : actions.Failed > 0 ? "Create asset failed" : "Create asset planned (dry run)";
        if (executed)
            await db.SourceRecords.Where(r => r.ClusterId == clusterId).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        Audit(db, user, $"cluster:{cluster.ClusterKey}", "unknown device",
            executed ? $"TOPdesk asset {createdId} created ({template.Name}, {name})" : actions.Failed > 0 ? "create asset failed" : $"create asset planned (dry run): {template.Name}, {name}", now);
        await db.SaveChangesAsync(ct);
        if (actions.Failed > 0)
        {
            var err = await db.PlannedActions.AsNoTracking().Where(p => p.RunId == run.Id).Select(p => p.Error).FirstOrDefaultAsync(ct);
            return new(false, "TOPdesk create failed: " + err);
        }
        return executed
            ? new(true, $"TOPdesk asset created ({createdId}). The records link to it in the next run.")
            : new(true, "Dry run: the asset creation was recorded as a planned action, nothing was written to TOPdesk.");
    }

    private static string Describe(SourceRecordEntity r) =>
        r.DeviceId is null ? $"unlinked ({r.MatchOutcome})" : $"linked to {r.DeviceId} via {r.MatchMethod ?? "-"}";

    private static async Task CloseCandidatesAsync(TopFeedDbContext db, Guid recordId, string status, string user, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var c in await db.MatchCandidates.Where(x => x.SourceRecordEntityId == recordId && x.Status == "open").ToListAsync(ct))
        {
            c.Status = status;
            c.ResolvedAt = now;
            c.ResolvedBy = user;
        }
    }

    private static async Task MarkDirtyAsync(TopFeedDbContext db, IEnumerable<Guid?> ids, string reason, CancellationToken ct)
    {
        foreach (var id in ids.Where(x => x is not null).Distinct())
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d is null) continue;
            d.Dirty = true;
            d.DirtyReason = reason;
        }
    }

    private static void Audit(TopFeedDbContext db, string user, string key, string? oldValue, string? newValue, DateTimeOffset at) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = at, User = user, Area = AuditArea, Key = key, OldValue = oldValue, NewValue = newValue });
}
