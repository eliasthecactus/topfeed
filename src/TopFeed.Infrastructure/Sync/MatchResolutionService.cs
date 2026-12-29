using System.Collections.Concurrent;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <param name="Executed">
/// True only when the action was really carried out in TOPdesk (set by <see cref="MatchResolutionService.CreateAssetForClusterAsync"/>
/// when the asset was created). False for a failure and for a dry run, where <paramref name="Ok"/> is true but nothing was written.
/// </param>
public sealed record ResolutionResult(bool Ok, string Message, bool Executed = false);

/// <summary>
/// Record of a TOPdesk asset being created for an unknown device, kept in the settings table (key
/// <c>cluster_claim:&lt;cluster ID&gt;</c>) until a sync run that started after the asset existed has matched.
/// A run that started earlier may have read TOPdesk without the asset: its records still look unknown, and without the
/// claim the cluster rebuild would open the cluster again, ready for a second asset.
/// </summary>
/// <param name="StartedAt">When the cluster was claimed.</param>
/// <param name="CreatedAt">When TOPdesk had created the asset; null while the call runs.</param>
public sealed record ClusterClaim(DateTimeOffset StartedAt, DateTimeOffset? CreatedAt)
{
    public const string KeyPrefix = "cluster_claim:";

    /// <summary>A claim without result is given up after this time (the process stopped during the TOPdesk call).</summary>
    public static readonly TimeSpan InProgressTimeout = TimeSpan.FromMinutes(15);

    public static string Key(Guid clusterId) => KeyPrefix + clusterId.ToString("N");

    /// <summary>True while a sync run that started at <paramref name="runStartedAt"/> must leave the cluster resolved.</summary>
    public bool Holds(DateTimeOffset runStartedAt, DateTimeOffset clock) =>
        CreatedAt is { } created ? runStartedAt <= created : clock - StartedAt < InProgressTimeout;
}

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
        if (device?.TopdeskReadAt is null) return new(false, "Device is outside the current TOPdesk inventory.");
        if (r.DeviceId == deviceId && r.MatchMethod == nameof(MatchMethod.Manual) && r.MatchOutcome == "Linked") return new(true, "Already bound.");

        var now = DateTimeOffset.UtcNow;
        var oldDevice = r.DeviceId;
        var oldCluster = r.ClusterId;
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
        // With its last record linked, the unknown device is no longer one. Left open until the next run, it would be
        // listed as not in TOPdesk, ready to be created a second time.
        if (oldCluster is { } cluster)
            await db.UnknownClusters.Where(c => c.Id == cluster && !db.SourceRecords.Any(x => x.ClusterId == cluster && !x.IsDeleted))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Resolved, true), ct);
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

    /// <summary>
    /// The one asset the open decisions of a machine leave, so that it can be confirmed together with other machines.
    /// Null, with the reason, when someone has to look: its identifiers point to several assets, or more than one asset is
    /// possible. When rules exclude the only one, it comes with <see cref="Likely.RuledOut"/>: only someone who decides
    /// that it is the same machine after all links it.
    /// </summary>
    public static Likely LikelyAsset(IEnumerable<MatchCandidateEntity> decisions)
    {
        var open = decisions.Select(d => (d.Outcome, Data: Json.TryRead<AlertService.MatchData>(d.CandidatesJson))).ToList();
        if (open.Any(d => d.Outcome == nameof(MatchOutcome.Conflict) || d.Data?.ConflictingDevices is { Count: > 0 }))
            return new(null, "Points to several assets");
        var assets = open.SelectMany(d => d.Data?.Candidates ?? []).GroupBy(c => c.DeviceId).ToList();
        var possible = assets.Where(g => g.All(c => c.Veto is null)).Select(g => g.MaxBy(c => c.Score)!).ToList();
        return (possible.Count, assets.Count) switch
        {
            (1, _) => new(possible[0], null),
            (0, 0) => new(null, "No likely asset"),
            // Its records can be excluded by different rules: all of them are named, with the values they compared.
            (0, 1) => new(assets[0].MaxBy(c => c.Score)! with { Evidence = assets[0].SelectMany(c => c.Evidence).Distinct().ToList() }, null, MatchText.RuledOut(assets[0])),
            (0, _) => new(null, $"{assets.Count} assets have the name, and rules exclude all of them"),
            _ => new(null, $"{possible.Count} assets are possible"),
        };
    }

    /// <summary>What <see cref="LikelyAsset"/> found.</summary>
    /// <param name="Asset">The asset to confirm.</param>
    /// <param name="Why">Why there is none.</param>
    /// <param name="RuledOut">The rules that exclude <paramref name="Asset"/>; null when nothing speaks against it.</param>
    public sealed record Likely(CandidateScore? Asset, string? Why, string? RuledOut = null);

    /// <summary>
    /// Links all records of a machine to its likely asset (<see cref="LikelyAsset"/>). Refused when the decision is not
    /// the one that was confirmed any more: a list with many machines can be older than the last sync run.
    /// </summary>
    /// <param name="decisionIds">The open decisions of the machine, as they were shown.</param>
    /// <param name="ruledOut">The rules that exclude the asset (<see cref="Likely.RuledOut"/>), as they were shown to someone who links it anyway.</param>
    public async Task<ResolutionResult> ConfirmLikelyAssetAsync(IReadOnlyCollection<Guid> decisionIds, Guid deviceId, string user, string? ruledOut = null, CancellationToken ct = default)
    {
        List<Guid> records;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var decided = await db.MatchCandidates.AsNoTracking().Where(c => decisionIds.Contains(c.Id) && c.Status == "open")
                .Select(c => c.SourceRecordEntityId).ToListAsync(ct);
            var clusters = await db.SourceRecords.AsNoTracking().Where(r => decided.Contains(r.Id) && r.ClusterId != null)
                .Join(db.UnknownClusters.Where(c => !c.Resolved), r => r.ClusterId, c => c.Id, (r, c) => c.Id).Distinct().ToListAsync(ct);
            records = await db.SourceRecords.AsNoTracking()
                .Where(r => !r.IsDeleted && (decided.Contains(r.Id) || r.ClusterId != null && clusters.Contains(r.ClusterId.Value))).Select(r => r.Id).ToListAsync(ct);
            var open = await db.MatchCandidates.AsNoTracking().Where(c => c.Status == "open" && records.Contains(c.SourceRecordEntityId)).ToListAsync(ct);
            var likely = LikelyAsset(open);
            if (decided.Count == 0 || decided.Count != decisionIds.Count || likely.Asset?.DeviceId != deviceId || likely.RuledOut is { } now && now != ruledOut)
                return new(false, "The decision changed since the list was loaded. Look at the machine again.");
        }
        foreach (var id in records)
            if (await BindAsync(id, deviceId, user, ruledOut is null ? "likely asset confirmed" : $"linked although {ruledOut}", ct) is { Ok: false } failed) return failed;
        return new(true, records.Count == 1 ? "1 record linked." : $"{records.Count} records linked.");
    }

    /// <summary>Rejects an open candidate or conflict and keeps the record unlinked until its identity changes.</summary>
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
        var r = await db.SourceRecords.FirstOrDefaultAsync(x => x.Id == c.SourceRecordEntityId, ct);
        if (r != null)
        {
            var old = r.DeviceId;
            r.DeviceId = null;
            r.MatchMethod = null;
            r.MatchConfidence = null;
            r.MatchOutcome = "Unmatched";
            r.ManualIdentityHash = MatchingService.IdentityOf(r);
            r.SupersededBy = null;
            r.IsWeakLink = false;
            r.NeedsMatch = false;
            r.NeedsRevalidation = false;
            r.MatchReason = "manual rejection";
            r.BoundAt = now;
            r.BoundBy = user;
            if (old != null) await MarkDirtyAsync(db, [old], "conflict rejected", ct);
        }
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
        var normalized = Core.Normalization.SerialNormalizer.Normalize(serial, new HashSet<string>()) ?? serial.Trim().ToUpperInvariant();
        var rules = await settings.RulesAsync(ct);
        if (rules.ExtraSerialBlocklist.Contains(serial.Trim(), StringComparer.OrdinalIgnoreCase)
            || rules.ExtraSerialBlocklist.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            return new(true, "Serial is already on the blocklist.");
        await settings.SetAsync(SettingKeys.Rules, rules with { ExtraSerialBlocklist = [.. rules.ExtraSerialBlocklist, normalized] }, user, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.SourceRecords.Where(r => r.Serial == normalized || r.Serial == serial.Trim())
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.NeedsRevalidation, true), ct);
        return new(true, "Serial added to the blocklist; affected records are re-matched in the next run.");
    }

    /// <summary>Template and fields proposed for a new TOPdesk asset of an unknown cluster (TOPdesk field ID → value).</summary>
    /// <param name="templateKey">Use this template instead of the one template routing chose.</param>
    public async Task<(string Name, AssetTemplate? Template, Dictionary<string, string?> Fields)> ProposeAssetAsync(Guid clusterId, CancellationToken ct = default,
        string? templateKey = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId, ct)
                ?? throw new InvalidOperationException("Unknown device not found.");
        var mapping = await settings.MappingAsync(ct);
        var template = templateKey is null ? SuggestedTemplate(mapping, c.SuggestedTemplate) : mapping.Template(templateKey);
        var (fields, value) = await ProposeAsync(db, c, mapping, (await settings.RulesAsync(ct)).ToMergePolicy(), template, ct);
        // The template's own Asset-ID pattern ("PC-{serial}", "PC-{counter:5}"), else the hostname, or the name of a virtual
        // machine without one: a serial number tells nobody which machine it is. A counter shows the next free number; it is
        // only taken when the asset is created.
        string? own = null;
        if (!string.IsNullOrWhiteSpace(template?.AssetIdPattern))
        {
            var tdCfg = (await integrations.GetConfigsAsync(ct)).Active(IntegrationType.Topdesk);
            own = await new AssetIdNumbering(db, tdCfg is null ? null : topdeskFactory.Create(tdCfg)).PeekAsync(template.AssetIdPattern, value, null, ct);
        }
        var name = own ?? (c.Hostname ?? VmNames.Of(c) ?? c.Serial ?? c.ClusterKey).ToUpperInvariant();
        return (name, template, fields);
    }

    /// <summary>Fields for a new asset in another template, from the records of the unknown device.</summary>
    public async Task<Dictionary<string, string?>> ProposeFieldsAsync(Guid clusterId, string? templateKey, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId, ct)
                ?? throw new InvalidOperationException("Unknown device not found.");
        var mapping = await settings.MappingAsync(ct);
        return (await ProposeAsync(db, c, mapping, (await settings.RulesAsync(ct)).ToMergePolicy(), mapping.Template(templateKey), ct)).Fields;
    }

    /// <summary>
    /// The values the sync would write once the asset exists: the records merged with the source priority, value rules
    /// and DNS suffixes of the Rules page, so a new asset does not start out different from what TopFeed then wants
    /// (a serial number in the matching form "VMWARE42...", a hostname in lower case, the value of whichever record came
    /// first). A field the merge leaves empty (all its sources timed out, say) takes the first record's value.
    /// </summary>
    /// <returns>The fields by TOPdesk field ID, and the merged value of a TopFeed field key (for an Asset-ID pattern).</returns>
    private static async Task<(Dictionary<string, string?> Fields, Func<string, string?> Value)> ProposeAsync(TopFeedDbContext db, UnknownClusterEntity c,
        TopdeskMappingConfig mapping, MergePolicy policy, AssetTemplate? template, CancellationToken ct)
    {
        var records = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == c.Id && !r.IsDeleted).OrderBy(r => r.Id).ToListAsync(ct);
        var parsed = records.Select(r =>
        {
            var rec = Json.Read<SourceRecord>(r.NormalizedJson);
            if (rec.LastSeen is null && r.LastSeenAt is not null) rec = rec with { LastSeen = r.LastSeenAt };
            return (Entity: r, Record: rec);
        }).ToList();
        var merged = new FieldMerger(policy).Merge(
            parsed.Select(p => new LinkedRecord(p.Record, p.Entity.SupersededBy is not null, p.Entity.IdentityUnstable, p.Entity.IsWeakLink)).ToList(),
            DateTimeOffset.UtcNow).Fields;
        string? Value(string key) =>
            merged.TryGetValue(key, out var f) && !string.IsNullOrWhiteSpace(f.Value) ? f.Value
            : parsed.Select(p => p.Record.Field(key)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var fields = new Dictionary<string, string?>();
        foreach (var m in template?.Fields ?? [])
        {
            var v = m.FieldKey switch
            {
                FieldKeys.Serial => Value(m.FieldKey) ?? c.Serial,
                FieldKeys.Hostname => Value(m.FieldKey) ?? c.Hostname,
                _ => Value(m.FieldKey),
            };
            if (!string.IsNullOrWhiteSpace(v)) fields.TryAdd(m.TopdeskFieldId, v);
        }
        // Serial number and hostname are what later finds the asset again, so they are written even if not in the mapping
        // (in the field of the fallback template). A phone or tablet has no hostname worth keeping.
        var type = DeviceClassifier.Classify(new MergedDevice(merged, null)).Type;
        if ((Value(FieldKeys.Serial) ?? c.Serial) is { } serial) fields.TryAdd(mapping.FieldId(template?.Key, FieldKeys.Serial), serial);
        if (type is not (DeviceType.Phone or DeviceType.Tablet) && (Value(FieldKeys.Hostname) ?? c.Hostname) is { } host)
            fields.TryAdd(mapping.FieldId(template?.Key, FieldKeys.Hostname), host);
        string? Any(string key) => Value(merged.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) ?? key);
        return (fields, key => key switch
        {
            FieldKeys.Serial => Any(key) ?? c.Serial,
            FieldKeys.Hostname => Any(key) ?? c.Hostname,
            _ => Any(key),
        });
    }

    /// <summary>
    /// The template stored as suggestion. Unknown devices from 0.2 hold a type ("Server (Virtual, Os)") instead of a
    /// key: routed by that type alone.
    /// </summary>
    public static AssetTemplate? SuggestedTemplate(TopdeskMappingConfig mapping, string? suggested)
    {
        if (mapping.Template(suggested) is { } t) return t;
        var head = suggested?.Split(' ', '(')[0];
        var type = Enum.TryParse<DeviceType>(head, true, out var k) ? k : DeviceType.Computer;
        return mapping.Choose(_ => [], new Classification(type, ServerType.Unknown, ServerRole.Unknown, "stored type")).Template;
    }

    /// <summary>
    /// Creates a TOPdesk asset for an unknown cluster. Goes through <see cref="ActionDispatcher"/> (write kind
    /// <see cref="WriteKind.TopdeskAssetCreate"/>, caused by the cluster's integrations): in dry run it is only planned.
    /// When executed, the cluster's records are re-matched in the next run and link to the new asset by serial or hostname.
    /// </summary>
    public Task<ResolutionResult> CreateAssetForClusterAsync(Guid clusterId, string templateKey, string name,
        IReadOnlyDictionary<string, string?> fields, string user, CancellationToken ct = default) =>
        CreateAssetAsync(clusterId, templateKey, name, fields, user, null, ct);

    /// <summary>What the creations of one bulk action share: one entry on the Sync runs page, and the templates, which take a TOPdesk request each to read.</summary>
    private sealed record CreateBatch(SyncRunEntity Run, ITopdeskClient Client, IReadOnlyList<TopdeskTemplate> Templates)
    {
        /// <summary>The Asset-IDs given so far.</summary>
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly ConcurrentDictionary<Guid, bool> RunningBatches = new();
    /// <summary>The runs of bulk creations this process works on now: a sync that starts meanwhile must not take them for interrupted ones.</summary>
    internal static List<Guid> ActiveBatchRuns => [.. RunningBatches.Keys];

    /// <summary>
    /// Creates the TOPdesk assets of several unknown devices, one after the other, each with the name and values TopFeed
    /// proposes for it. One that fails does not stop the others. Dry run is respected for each, as it is at that moment.
    /// </summary>
    /// <param name="templateKey">The template for all of them; null takes the one proposed for each.</param>
    /// <param name="done">Called after each unknown device with its result.</param>
    /// <param name="stop">Ends the work before the next unknown device; the one being created is finished.</param>
    public async Task CreateProposedAssetsAsync(IReadOnlyCollection<Guid> clusterIds, string? templateKey, string user,
        Func<Guid, ResolutionResult, Task> done, CancellationToken stop = default)
    {
        var topdesk = (await integrations.GetConfigsAsync(stop)).Active(IntegrationType.Topdesk)
            ?? throw new InvalidOperationException("No enabled TOPdesk integration.");
        var client = topdeskFactory.Create(topdesk.WithStatusField((await settings.MappingAsync(stop)).StatusFieldId));
        var templates = await client.GetTemplatesAsync(stop);
        var run = new SyncRunEntity
        {
            Id = Guid.CreateVersion7(), Job = CreateJob, StartedAt = DateTimeOffset.UtcNow, DryRun = (await settings.DryRunAsync(stop)).Global, Status = "running",
        };
        int created = 0, planned = 0;
        var failed = new List<string>();
        RunningBatches[run.Id] = true;
        try
        {
            await using (var db = await dbFactory.CreateDbContextAsync(stop))
            {
                db.SyncRuns.Add(run);
                await db.SaveChangesAsync(stop);
            }
            var batch = new CreateBatch(run, client, templates);
            foreach (var id in clusterIds)
            {
                if (stop.IsCancellationRequested) break;
                ResolutionResult result;
                try { result = await CreateProposedAssetAsync(id, templateKey, user, batch); }
                catch (Exception ex) { result = new(false, ex.Message); }
                if (!result.Ok) failed.Add(result.Message);
                else if (result.Executed) created++;
                else planned++;
                await done(id, result);
            }
        }
        finally
        {
            // Also when the page that asked is gone: the run must not stay "running".
            var left = clusterIds.Count - created - planned - failed.Count;
            var summary = $"Create assets for {clusterIds.Count} unknown device(s): {created} created, {planned} planned (dry run), {failed.Count} failed"
                + (left > 0 ? $", {left} not done (stopped)" : "") + string.Concat(failed.GroupBy(f => f).Select(g => $"\n{g.Key}" + (g.Count() > 1 ? $" ({g.Count()} times)" : "")));
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            await db.SyncRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, failed.Count == 0 ? "ok" : created + planned > 0 ? "partial" : "failed")
                .SetProperty(r => r.FinishedAt, DateTimeOffset.UtcNow)
                .SetProperty(r => r.Summary, summary), CancellationToken.None);
            RunningBatches.TryRemove(run.Id, out _);
        }
    }

    private async Task<ResolutionResult> CreateProposedAssetAsync(Guid clusterId, string? templateKey, string user, CreateBatch batch)
    {
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var c = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId);
            if (c is null || c.Resolved) return new(false, "It is linked or created already.");
            // As in the sync: creating it while a likely asset waits for a decision could create it a second time.
            if (await db.MatchCandidates.AnyAsync(m => m.Status == "open" && db.SourceRecords.Any(r => r.Id == m.SourceRecordEntityId && r.ClusterId == clusterId && !r.IsDeleted)))
                return new(false, "It needs a decision first: an asset in TOPdesk may belong to it.");
            var (name, template, fields) = await ProposeAssetAsync(clusterId, templateKey: templateKey);
            if (template is null) return new(false, "No hardware template is set up for it on the TOPdesk mapping page.");
            // The name would be the internal key of the group, which says nothing to anyone.
            if (c.Hostname is null && c.Serial is null && string.Equals(name, c.ClusterKey, StringComparison.OrdinalIgnoreCase))
                return new(false, "It has no hostname and no serial number. Open it to give the asset a name.");
            // One by one an admin sees the name and can change it; here nobody would notice a second asset of the same
            // name. A counter gives a free number each time (in dry run the same one, as none is taken).
            var counted = AssetIdPattern.HasCounter(template.AssetIdPattern);
            if (!counted && batch.Names.Contains(name)) return new(false, $"Another machine of this selection gets the Asset-ID {name}.");
            if (!counted && await db.Devices.AnyAsync(d => d.TopdeskReadAt != null && d.TopdeskName.ToUpper() == name.ToUpper()))
                return new(false, $"TOPdesk already has an asset {name}. Link the machine to it, or open it to give the new asset another name.");
            var result = await CreateAssetAsync(clusterId, template.Key, name, fields, user, batch, CancellationToken.None);
            if (result.Ok) batch.Names.Add(name);
            return result;
        }
    }

    private const string CreateJob = "manual: create asset";

    private async Task<ResolutionResult> CreateAssetAsync(Guid clusterId, string templateKey, string name,
        IReadOnlyDictionary<string, string?> fields, string user, CreateBatch? batch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return new(false, "Name is required.");
        var configs = await integrations.GetConfigsAsync(ct);
        var tdCfg = configs.Active(IntegrationType.Topdesk);
        if (tdCfg is null) return new(false, "No enabled TOPdesk integration.");
        var mapping = await settings.MappingAsync(ct);
        var dryCfg = await settings.DryRunAsync(ct);
        var dry = dryCfg.ToSettings(configs.Where(c => c.DryRun).Select(c => c.Id));
        var client = batch?.Client ?? topdeskFactory.Create(tdCfg.WithStatusField(mapping.StatusFieldId));

        if (mapping.Template(templateKey) is not { } template) return new(false, "This template is not on the TOPdesk mapping page.");
        var templateRef = template.Reference;
        var templates = batch?.Templates ?? await client.GetTemplatesAsync(ct);
        var t = templates.FirstOrDefault(x => x.Id == templateRef) ?? templates.FirstOrDefault(x => string.Equals(x.Name, templateRef, StringComparison.OrdinalIgnoreCase));
        if (t is null) return new(false, $"TOPdesk template '{templateRef}' not found.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cluster = await db.UnknownClusters.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clusterId, ct);
        if (cluster is null) return new(false, "Unknown device not found.");
        if (cluster.Resolved) return new(false, "Unknown device is already resolved.");
        var causing = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == clusterId).Select(r => r.IntegrationId).Distinct().ToListAsync(ct);

        var isLive = !dry.IsDry(WriteKind.TopdeskAssetCreate, causing);
        // For an Asset-ID with {counter}: the values of the pattern, and the numbering that takes the number.
        var pattern = template.AssetIdPattern;
        var (_, patternValue) = await ProposeAsync(db, cluster, mapping, (await settings.RulesAsync(ct)).ToMergePolicy(), template, ct);
        var numbering = new AssetIdNumbering(db, client);
        // A template with an Asset-ID pattern of its own gets the name; one without leaves it to TOPdesk's numbering, if any.
        var keepName = !string.IsNullOrWhiteSpace(template.AssetIdPattern);
        var now = DateTimeOffset.UtcNow;
        // Atomically claim the cluster before calling TOPdesk so concurrent clicks cannot create duplicate assets. The
        // claim is also recorded (ClusterClaim), in the same transaction: a sync run that read TOPdesk before the asset
        // existed still sees the device as unknown and would otherwise open the cluster again for a second asset.
        var claimKey = ClusterClaim.Key(clusterId);
        if (isLive)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var claimed = await db.UnknownClusters.Where(x => x.Id == clusterId && !x.Resolved)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Resolved, true), ct);
            if (claimed == 0) return new(false, "Unknown device is already resolved.");
            await db.Settings.Where(x => x.Key == claimKey).ExecuteDeleteAsync(ct);
            db.Settings.Add(new SettingEntity { Key = claimKey, ValueJson = Json.Write(new ClusterClaim(now, null)), UpdatedAt = now, UpdatedBy = user });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // Once the cluster is claimed, the creation is not abandoned half way: a cancelled request (a closed browser
        // tab) would otherwise leave the asset created without TopFeed knowing, or the claim without an asset.
        var live = isLive ? CancellationToken.None : ct;
        var reached = false;
        var run = batch?.Run ?? new SyncRunEntity { Id = Guid.CreateVersion7(), Job = CreateJob, StartedAt = now, DryRun = dry.Global, Status = "running" };
        if (batch is null) db.SyncRuns.Add(run);
        var actions = new ActionDispatcher(db, dry, run.Id);
        Dictionary<string, string?> payload;
        List<string> notes;
        string? createdId = null;
        bool executed;
        try
        {
        (payload, notes) = await DropdownPayloadAsync(db, template, t, fields, live);
        executed = await actions.RunAsync(new PlannedAction(
                WriteKind.TopdeskAssetCreate, $"new {template.Name} asset",
                $"Create {template.Name} asset {name} for unknown device {cluster.Hostname ?? VmNames.Of(cluster) ?? cluster.Serial ?? cluster.ClusterKey}",
                null, Json.Write(new { template = t.Name, name, fields = payload }), $"manual action by {user}", null, causing),
            async () =>
            {
                reached = true;
                async Task<string> Create(string assetName)
                {
                    try { return await client.CreateAssetAsync(t.Id, assetName, payload, live, keepName); }
                    catch (TopdeskApiException ex) when (ex.FieldErrors().Where(e => payload.ContainsKey(e.Field)).ToList() is { Count: > 0 } refused)
                    {
                        // A refused field value (an unknown dropdown option, say) must not stop the asset: create it without them.
                        foreach (var (field, message) in refused.DistinctBy(e => e.Field))
                        {
                            notes.Add($"{FieldName(t, field)}: TOPdesk refused '{payload[field]}'{(message is null ? "" : $" ({message})")}");
                            payload.Remove(field);
                        }
                        return await client.CreateAssetAsync(t.Id, assetName, payload, live, keepName);
                    }
                }
                var asked = name.Trim();
                try
                {
                    createdId = await Create(asked);
                    await numbering.TakeIfOfFormAsync(pattern, patternValue, asked, live);
                }
                catch (TopdeskApiException ex) when (AssetIdNumbering.NameRefused(ex) && AssetIdNumbering.OfForm(pattern, patternValue, asked))
                {
                    // The number was taken in the meantime (another asset created since the proposal): the next free one.
                    string? used = null;
                    createdId = await numbering.CreateAsync(pattern, patternValue, null, n => { used = n; return Create(n); }, live)
                        ?? throw new InvalidOperationException("The Asset-ID pattern gives no Asset-ID for this device any more.");
                    notes.Add($"TOPdesk refused the Asset-ID {asked}; the asset got {used}, the next free number");
                }
            }, ct: live);
        }
        catch when (isLive && !reached)
        {
            // Nothing was sent to TOPdesk: the claim must not hold the unknown device as resolved for its 15 minutes.
            await ReleaseClaimAsync(db, clusterId, claimKey);
            throw;
        }

        if (isLive && !executed)
        {
            // The live write failed: release the claim so the admin can retry.
            await ReleaseClaimAsync(db, clusterId, claimKey);
        }
        else if (isLive)
        {
            // The asset exists from now on: the claim holds against every sync run that started before this moment.
            var done = Json.Write(new ClusterClaim(now, DateTimeOffset.UtcNow));
            await db.Settings.Where(x => x.Key == claimKey).ExecuteUpdateAsync(s => s.SetProperty(x => x.ValueJson, done), CancellationToken.None);
        }

        // The run of a bulk action is not tracked here; CreateProposedAssetsAsync closes it with the numbers of all.
        run.FinishedAt = DateTimeOffset.UtcNow;
        run.Status = actions.Failed > 0 ? "failed" : "ok";
        run.Summary = executed ? $"Created TOPdesk asset {createdId}" : actions.Failed > 0 ? "Create asset failed" : "Create asset planned (dry run)";
        if (executed)
            await db.SourceRecords.Where(r => r.ClusterId == clusterId).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), live);
        var leftEmpty = notes.Count == 0 ? "" : $" Left empty: {string.Join("; ", notes)}.";
        Audit(db, user, $"cluster:{cluster.ClusterKey}", "unknown device",
            (executed ? $"TOPdesk asset {createdId} created ({template.Name}, {name})" : actions.Failed > 0 ? "create asset failed" : $"create asset planned (dry run): {template.Name}, {name}") + leftEmpty, now);
        await db.SaveChangesAsync(live);
        if (actions.Failed > 0)
        {
            var err = await db.PlannedActions.AsNoTracking().Where(p => p.RunId == run.Id && p.Error != null).OrderByDescending(p => p.CreatedAt).Select(p => p.Error).FirstOrDefaultAsync(live);
            return new(false, "TOPdesk create failed: " + err);
        }
        return executed
            ? new(true, $"TOPdesk asset created ({createdId}). The records link to it in the next run.{leftEmpty}", Executed: true)
            : new(true, $"Dry run: the asset creation was recorded as a planned action, nothing was written to TOPdesk.{leftEmpty}");
    }

    private static async Task ReleaseClaimAsync(TopFeedDbContext db, Guid clusterId, string claimKey)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await db.Settings.Where(x => x.Key == claimKey).ExecuteDeleteAsync(CancellationToken.None);
        await db.UnknownClusters.Where(x => x.Id == clusterId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Resolved, false), CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>
    /// The field values for a new asset, with dropdown values translated into option IDs (translations on the mapping
    /// page first, then the option names). A dropdown value without a matching option is left out and noted.
    /// </summary>
    private static async Task<(Dictionary<string, string?> Payload, List<string> Notes)> DropdownPayloadAsync(TopFeedDbContext db, AssetTemplate template,
        TopdeskTemplate t, IReadOnlyDictionary<string, string?> fields, CancellationToken ct)
    {
        var known = await TopdeskReader.OptionsAsync(db, ct);
        var payload = new Dictionary<string, string?>();
        var notes = new List<string>();
        foreach (var (fieldId, raw) in fields)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var options = (known.GetValueOrDefault(fieldId) ?? []).Concat(t.Fields.FirstOrDefault(f => f.Id == fieldId)?.Options ?? []);
            var mapping = template.Fields.FirstOrDefault(m => m.TopdeskFieldId == fieldId) ?? new FieldMapping("", fieldId);
            var value = DropdownValue.Resolve(raw, mapping.WithOptions(options).DropdownOptions);
            if (value is null) notes.Add($"{FieldName(t, fieldId)}: '{raw}' is not an option of this TOPdesk field");
            else payload[fieldId] = value;
        }
        return (payload, notes);
    }

    /// <summary>Known options of the TOPdesk fields of a template, per field ID: for selection lists when creating an asset.</summary>
    public async Task<Dictionary<string, List<(string Id, string Name)>>> DropdownOptionsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await TopdeskReader.OptionsAsync(db, ct);
    }

    private static string FieldName(TopdeskTemplate t, string fieldId) =>
        t.Fields.FirstOrDefault(f => f.Id == fieldId)?.Name is { } n && n != fieldId ? $"{n} ({fieldId})" : fieldId;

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
