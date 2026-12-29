using TopFeed.Core.Classification;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record MatchStats(int Processed, int Linked, int WeakLinked, int Conflicts, int Candidates, int Unmatched, int OutOfScope, int Clusters);

/// <summary>Runs the matcher over all records that need it (spec 5) and maintains unknown-device clusters (5.8).</summary>
public sealed class MatchingService(MatchSettings settings, IReadOnlySet<string> inUseStatuses, TopdeskMappingConfig mapping)
{
    private readonly DeviceMatcher _matcher = new(settings);

    /// <summary>For tests: runs after the last pass, before the records of this run are marked as done.</summary>
    internal Func<Task>? BeforeFinish { get; init; }

    public async Task<MatchStats> RunAsync(TopFeedDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        int processed = 0, linked = 0, weak = 0, conflicts = 0, candidates = 0, unmatched = 0, oos = 0;
        var taken = new HashSet<Guid>();
        // Links that an earlier version made by name or MAC address for a source that now needs both (or the serial number)
        // are decided again: they become such a link or a suggestion.
        var strict = Enum.GetValues<SourceKind>().Where(k => SourceCapabilities.For(k).NameNeedsMac).Select(k => k.ToString()).ToArray();
        string[] byNameOrMac = [nameof(MatchMethod.HostnameScored), nameof(MatchMethod.HostnameWeak), nameof(MatchMethod.Mac)];
        await db.SourceRecords.Where(r => strict.Contains(r.Source) && !r.IsDeleted && r.DeviceId != null && r.ManualIdentityHash == null
                && r.MatchOutcome != "Conflict" && byNameOrMac.Contains(r.MatchMethod))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.IsWeakLink, true), ct);
        // One of these that waits for a decision links as soon as another source reports the MAC address of the device.
        var hourAgo = now.AddHours(-1);
        await db.SourceRecords.Where(r => strict.Contains(r.Source) && !r.IsDeleted && r.DeviceId == null && r.ManualIdentityHash == null
                && r.MatchOutcome == nameof(MatchOutcome.Candidate) && r.LastValidatedAt <= hourAgo)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        // Reconsider time-dependent matches daily, including maturing MACs.
        var cutoff = now.AddDays(-1);
        await db.SourceRecords.Where(r => !r.IsDeleted && r.ManualIdentityHash == null &&
            (r.DeviceId == null || r.IsWeakLink) && r.LastValidatedAt <= cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        // A conflict is only held while a decision is open for it. One without (dismissed before a dismissal unlinked
        // the record) is matched again, so it gets a decision or leaves the conflict state.
        await db.SourceRecords.Where(r => !r.IsDeleted && r.MatchOutcome == "Conflict" && r.ManualIdentityHash == null &&
            !db.MatchCandidates.Any(c => c.SourceRecordEntityId == r.Id && c.Status == "open"))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
        await MarkOutdatedDecisionsAsync(db, ct);
        await MarkSupersededAsync(db, ct);
        await SeedMacsAsync(db, settings.MacOuiBlocklist, now, ct);
        await db.SaveChangesAsync(ct);
        // Several passes: a record linked in pass 1 contributes its anchors, so records of other sources can link in pass 2.
        for (var pass = 0; pass < 3; pass++)
        {
            var pending = await PendingAsync(db, ct);
            if (pending.Count == 0) break;
            var index = await BuildIndexAsync(db, now, ct);
            var ids = pending.Select(r => r.Id).ToArray();
            var open = await db.MatchCandidates.Where(c => c.Status == "open" && ids.Contains(c.SourceRecordEntityId))
                .ToDictionaryAsync(c => c.SourceRecordEntityId, ct);
            var dismissed = (await db.MatchCandidates.Where(c => c.Status == "dismissed" && ids.Contains(c.SourceRecordEntityId))
                .Select(c => new { c.SourceRecordEntityId, c.IdentityHash }).ToListAsync(ct))
                .Select(c => (c.SourceRecordEntityId, c.IdentityHash)).ToHashSet();
            var newLinks = 0;
            foreach (var e in pending)
            {
                taken.Add(e.Id);
                // Both early exits answer the request for a revalidation too: left set, it would stay set for good
                // and keep the record out of the match index and the MAC index.
                if (e.DeviceId is { } id && index.Get(id) == null)
                {
                    e.NeedsMatch = false;
                    e.NeedsRevalidation = false;
                    continue;
                }
                // Manual decisions (link or unlink) hold while the record's identity is unchanged.
                if (e.ManualIdentityHash is { } pin)
                {
                    if (pin == IdentityOf(e)) { e.NeedsMatch = false; e.NeedsRevalidation = false; continue; }
                    e.ManualIdentityHash = null;
                }
                var record = Json.Read<SourceRecord>(e.NormalizedJson);
                var ctx = new MatchContext
                {
                    Now = now, CurrentDeviceId = e.DeviceId, ExistingIsWeak = e.IsWeakLink, NeedsRevalidation = e.NeedsRevalidation || e.MatchOutcome == "Conflict", RecordFirstSeen = e.FirstSeenAt,
                };
                var result = e.IdentityUnstable && e.DeviceId is null
                    ? MatchResult.Conflict("identity unstable (cloned IDs)", [])
                    : _matcher.Match(record, index, ctx);
                var before = e.DeviceId;
                await ApplyAsync(db, e, result, open.GetValueOrDefault(e.Id), dismissed.Contains((e.Id, IdentityOf(e))), now, ct);
                processed++;
                switch (result.Outcome)
                {
                    case MatchOutcome.Linked: linked++; break;
                    case MatchOutcome.WeakLinked: weak++; break;
                    case MatchOutcome.Conflict: conflicts++; break;
                    case MatchOutcome.Candidate: candidates++; break;
                    case MatchOutcome.OutOfScope: oos++; break;
                    default: unmatched++; break;
                }
                if (e.DeviceId != before) newLinks++;
                // Keep records pending for another pass when they might link once other records are linked.
                e.NeedsMatch = pass < 2 && result.Outcome is MatchOutcome.Unmatched or MatchOutcome.Candidate;
            }
            await MarkSupersededAsync(db, ct);
            await SeedMacsAsync(db, settings.MacOuiBlocklist, now, ct);
            await db.SaveChangesAsync(ct);
            if (newLinks == 0) break;
        }
        if (BeforeFinish is { } hook) await hook();
        // Records still pending after the last pass are done for this run. Tracked copies first, so they agree with
        // the database afterwards (a later "NeedsMatch = true" on them must be seen as a change).
        // Only the records this run took: a record marked meanwhile by someone else (saved rules, an asset created for
        // an unknown device, "ignore this serial number") keeps its mark for the next run.
        foreach (var e in db.SourceRecords.Local.Where(r => r.NeedsMatch && taken.Contains(r.Id)).ToList()) e.NeedsMatch = false;
        await db.SaveChangesAsync(ct);
        foreach (var chunk in taken.Chunk(1000))
            await db.SourceRecords.Where(r => r.NeedsMatch && chunk.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, false), ct);
        // A deleted record is not matched; it is marked again when it comes back.
        await db.SourceRecords.Where(r => r.NeedsMatch && r.IsDeleted).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, false), ct);
        var clusters = await RebuildClustersAsync(db, now, ct);
        return new MatchStats(processed, linked, weak, conflicts, candidates, unmatched, oos, clusters);
    }

    /// <summary>
    /// An open decision that names an asset TOPdesk no longer has is made again: the evidence may point to a single asset
    /// now. By what is there, not by what the read of this run noticed: the asset may have gone long ago, and a run that
    /// stopped after the read must not leave the decision behind. A link to such an asset is released with it: a record
    /// that waits for a decision is not known to belong there, and a record linked to a missing asset is never matched.
    /// Links without an open decision stay: their asset may only have left the scope and come back.
    /// </summary>
    private static async Task MarkOutdatedDecisionsAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var open = await db.MatchCandidates.AsNoTracking().Where(c => c.Status == "open")
            .Join(db.SourceRecords.Where(r => !r.IsDeleted), c => c.SourceRecordEntityId, r => r.Id, (c, r) => new { r.Id, r.DeviceId, c.CandidatesJson }).ToListAsync(ct);
        var named = open.Select(o => (o.Id, Devices: Json.TryRead<AlertService.MatchData>(o.CandidatesJson) is { } m
            ? (m.ConflictingDevices ?? []).Concat((m.Candidates ?? []).Select(c => c.DeviceId)).Concat(o.DeviceId is { } linked ? [linked] : []).ToList() : [])).ToList();
        var ids = named.SelectMany(n => n.Devices).Distinct().ToList();
        if (ids.Count == 0) return;
        var present = (await db.Devices.Where(d => d.TopdeskReadAt != null && ids.Contains(d.Id)).Select(d => d.Id).ToListAsync(ct)).ToHashSet();
        var outdated = named.Where(n => n.Devices.Any(d => !present.Contains(d))).Select(n => n.Id).ToList();
        if (outdated.Count == 0) return;
        await db.SourceRecords.Where(r => outdated.Contains(r.Id) && r.ManualIdentityHash == null && r.DeviceId != null
                && !db.Devices.Any(d => d.Id == r.DeviceId && d.TopdeskReadAt != null))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, (Guid?)null).SetProperty(r => r.MatchMethod, (string?)null)
                .SetProperty(r => r.MatchConfidence, (int?)null).SetProperty(r => r.IsWeakLink, false), ct);
        await db.SourceRecords.Where(r => outdated.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
    }

    /// <summary>
    /// The records to match, with their state as it is in the database. NeedsMatch and NeedsRevalidation are also set
    /// with bulk updates that bypass the change tracker (above, the TOPdesk read, "ignore this serial number"), while
    /// the same context may already track the record from the source read. A plain query would hand back the tracked
    /// copy with its old values: "NeedsMatch = false" would then be no change, the record would stay pending in the
    /// database and be processed again in the next pass. All changes of the context are saved before this is called.
    /// </summary>
    private static async Task<List<SourceRecordEntity>> PendingAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var fresh = await db.SourceRecords.AsNoTracking().Where(r => r.NeedsMatch && !r.IsDeleted).ToListAsync(ct);
        var pending = new List<SourceRecordEntity>(fresh.Count);
        var local = db.SourceRecords.Local;
        foreach (var f in fresh)
        {
            if (local.FindEntry(f.Id) is { } tracked)
            {
                tracked.OriginalValues.SetValues(f);
                tracked.CurrentValues.SetValues(f);
                tracked.State = EntityState.Unchanged;
                pending.Add(tracked.Entity);
            }
            else
            {
                db.SourceRecords.Attach(f);
                pending.Add(f);
            }
        }
        return pending;
    }

    private static async Task ApplyAsync(TopFeedDbContext db, SourceRecordEntity e, MatchResult r,
        MatchCandidateEntity? candidate, bool dismissed, DateTimeOffset now, CancellationToken ct)
    {
        var oldDevice = e.DeviceId;
        e.MatchOutcome = r.Outcome.ToString();
        e.MatchReason = r.Reason;
        e.MatchEvidenceJson = r.Candidates.Count > 0 ? Json.Write(r.Candidates) : null;
        e.NeedsRevalidation = false;
        e.LastValidatedAt = now;

        switch (r.Outcome)
        {
            case MatchOutcome.Linked:
            case MatchOutcome.WeakLinked:
                if (e.DeviceId != r.DeviceId) e.BoundAt = now;
                e.DeviceId = r.DeviceId;
                e.MatchMethod = r.Method == MatchMethod.Existing && e.MatchMethod is not null ? e.MatchMethod : r.Method.ToString();
                e.MatchConfidence = r.Confidence;
                e.IsWeakLink = r.Outcome == MatchOutcome.WeakLinked;
                e.ClusterId = null;
                if (r.HardwareChanged) e.HardwareChanged = true;
                break;
            case MatchOutcome.Conflict:
            case MatchOutcome.Candidate:
                if (e.IsWeakLink) { e.DeviceId = null; e.IsWeakLink = false; e.MatchMethod = null; }
                if (candidate == null && dismissed)
                {
                    // The same decision was rejected for this identity before: the rejection stands, as when it was
                    // made. Without this the record would stay in conflict with nothing open to decide.
                    e.DeviceId = null;
                    e.MatchMethod = null;
                    e.MatchConfidence = null;
                    e.SupersededBy = null;
                    e.MatchOutcome = MatchOutcome.Unmatched.ToString();
                    e.MatchReason = "manual rejection";
                    e.ManualIdentityHash = IdentityOf(e);
                    break;
                }
                // An existing link survives a revalidation conflict until a human decides.
                UpsertCandidate(db, e, r, candidate, now);
                break;
            case MatchOutcome.OutOfScope:
                e.DeviceId = null;
                e.ClusterId = null;
                e.MatchMethod = null;
                break;
            default:
                if (e.MatchMethod != MatchMethod.Manual.ToString())
                {
                    e.DeviceId = null;
                    e.MatchMethod = null;
                    e.IsWeakLink = false;
                }
                break;
        }

        if (candidate != null && r.Outcome is not (MatchOutcome.Conflict or MatchOutcome.Candidate))
        {
            candidate.Status = "resolved";
            candidate.ResolvedAt = now;
            candidate.ResolvedBy = "matching";
        }

        foreach (var id in new[] { oldDevice, e.DeviceId }.Where(x => x is not null).Distinct())
        {
            var d = await db.Devices.FindAsync([id!.Value], ct);
            if (d is not null) { d.Dirty = true; d.DirtyReason = "link changed"; }
        }
    }

    public static string IdentityOf(SourceRecordEntity e) => e.ContentHash.Split('|')[0];

    private static void UpsertCandidate(TopFeedDbContext db, SourceRecordEntity e, MatchResult r, MatchCandidateEntity? c, DateTimeOffset now)
    {
        if (c is null)
            db.MatchCandidates.Add(c = new MatchCandidateEntity { Id = Guid.CreateVersion7(), SourceRecordEntityId = e.Id, CreatedAt = now });
        c.IdentityHash = IdentityOf(e);
        c.Outcome = r.Outcome.ToString();
        c.Reason = r.Reason;
        c.CandidatesJson = Json.Write(new { r.ConflictingDevices, r.Candidates, r.Hints });
    }

    /// <summary>How much longer a second Splashtop computer or Tenable OT asset of the same device must be seen before it takes over.</summary>
    internal static readonly TimeSpan DuplicateTakeover = TimeSpan.FromDays(7);

    /// <summary>
    /// Newer records of the same integration linked to the same device supersede older ones (reimage, re-enrolment).
    /// Splashtop computers go online and offline all day, and Tenable OT hears two assets of one device in turn, so there the one in use stays until another one has been seen
    /// for a week longer. Otherwise the values of the device would flip between the two.
    /// </summary>
    private static async Task MarkSupersededAsync(TopFeedDbContext db, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        // Only what the decision needs is read: the records themselves (with their JSON) are loaded, and tracked, only
        // where the decision changes something.
        var linked = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink)
            .Select(r => new { r.Id, r.DeviceId, r.IntegrationId, r.Source, r.BoundAt, r.LastSeenAt, r.FirstSeenAt, r.SupersededBy }).ToListAsync(ct);
        var changes = new Dictionary<Guid, Guid?>();
        foreach (var g in linked.GroupBy(r => (r.DeviceId, r.IntegrationId)))
        {
            var ordered = g.OrderByDescending(r => r.LastSeenAt ?? DateTimeOffset.MinValue).ThenByDescending(r => r.FirstSeenAt).ToList();
            if (ordered.Count > 1 && ordered[0].Source is nameof(SourceKind.Splashtop) or nameof(SourceKind.TenableOt)
                && ordered.Where(r => r.SupersededBy == null).MinBy(r => r.BoundAt ?? DateTimeOffset.MaxValue) is { } inUse
                && (ordered[0].LastSeenAt ?? DateTimeOffset.MinValue) - (inUse.LastSeenAt ?? DateTimeOffset.MinValue) <= DuplicateTakeover)
            {
                ordered.Remove(inUse);
                ordered.Insert(0, inUse);
            }
            if (ordered[0].SupersededBy != null || ordered.Skip(1).Any(x => x.SupersededBy != ordered[0].Id))
            {
                var d = await db.Devices.FindAsync([ordered[0].DeviceId!.Value], ct);
                if (d != null) d.Dirty = true;
            }
            if (ordered[0].SupersededBy != null) changes[ordered[0].Id] = null;
            foreach (var old in ordered.Skip(1).Where(x => x.SupersededBy != ordered[0].Id)) changes[old.Id] = ordered[0].Id;
        }
        foreach (var chunk in changes.Keys.Chunk(1000))
            foreach (var e in await db.SourceRecords.Where(r => chunk.Contains(r.Id)).ToListAsync(ct))
                e.SupersededBy = changes[e.Id];
    }

    /// <summary>MACs from classifying sources (push agent onboard adapters, network interfaces of vCenter and Azure VMs) seed the MAC index.</summary>
    private static async Task SeedMacsAsync(TopFeedDbContext db, IReadOnlySet<string> ouiBlocklist, DateTimeOffset now, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var linked = await db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && r.SupersededBy == null && !r.NeedsRevalidation && (r.Source == "PushAgent" || r.Source == "VCenter" || r.Source == "Azure"))
            .Select(r => new { r.DeviceId, r.NormalizedJson, r.LastSeenAt, r.LastReceivedAt }).ToListAsync(ct);
        var existing = await db.MacEntries.ToDictionaryAsync(m => (m.Mac, m.DeviceId), ct);
        foreach (var l in linked)
        {
            var rec = Json.Read<SourceRecord>(l.NormalizedJson);
            var seenAt = l.LastSeenAt ?? l.LastReceivedAt;
            foreach (var a in rec.Adapters)
            {
                if (!MacAddressNormalizer.CanSeedIndex(a, rec.Source)) continue;
                if (MacAddressNormalizer.CheckRecordSide(a, rec.Source, ouiBlocklist) != MacRejectReason.None) continue;
                var mac = MacAddressNormalizer.Normalize(a.Mac)!;
                if (existing.TryGetValue((mac, l.DeviceId!.Value), out var m))
                {
                    if (seenAt > m.LastSeenAt) m.LastSeenAt = seenAt;
                }
                else
                {
                    var entry = new MacEntryEntity { Mac = mac, DeviceId = l.DeviceId!.Value, FirstSeenAt = now, LastSeenAt = seenAt };
                    db.MacEntries.Add(entry);
                    existing[(mac, l.DeviceId!.Value)] = entry;
                }
            }
        }
        // A prefix added to the blocklist later also removes the MACs already in the index (VMware vNICs stay, as above).
        foreach (var stale in existing.Values.Where(m => m.Mac.Replace(":", "") is { Length: >= 6 } hex
                     && ouiBlocklist.Contains(hex[..6]) && !MacAddressNormalizer.VmwareOuis.Contains(hex[..6])))
            db.MacEntries.Remove(stale);
    }

    /// <summary>
    /// Targeted match index for a single incoming record (used for pending-agent previews on the ingest endpoint so
    /// unapproved agents cannot force a full-fleet DB load and JSON deserialization per HTTP request).
    /// </summary>
    public async Task<MatchIndex> BuildPreviewIndexAsync(TopFeedDbContext db, SourceRecord incoming, DateTimeOffset now, CancellationToken ct,
        Guid? currentDeviceId = null)
    {
        var facts = RecordFacts.From(incoming, settings);
        // The device the record is linked to now is always in the index, so the "existing link" step can apply.
        var candidateDeviceIds = new HashSet<Guid>();
        if (currentDeviceId is { } current) candidateDeviceIds.Add(current);

        if (facts.Serial is { } serial)
        {
            foreach (var id in await db.SourceRecords.AsNoTracking()
                .Where(r => r.DeviceId != null && !r.IsDeleted && r.Serial == serial)
                .Select(r => r.DeviceId!.Value).Distinct().ToListAsync(ct))
                candidateDeviceIds.Add(id);
        }
        if (facts.Hostname is { } host)
        {
            // The hostname comes from an agent nobody approved yet: it is data, never a pattern ("%" would load the
            // whole fleet). Names are equal, or equal on the first 15 characters when one side is a NetBIOS name
            // (HostnameNormalizer.AreEquivalent), so only a name of exactly 15 characters is looked up as a prefix.
            var lookup = HostnameNormalizer.LookupKey(host);
            var (full, pattern) = (EscapeLike(host), EscapeLike(lookup));
            var prefix = host.Length == 15;
            foreach (var id in await db.SourceRecords.AsNoTracking()
                .Where(r => r.DeviceId != null && !r.IsDeleted && r.Hostname != null
                    && (r.Hostname == host || r.Hostname == lookup || prefix && EF.Functions.Like(r.Hostname, pattern + "%", "\\")))
                .Select(r => r.DeviceId!.Value).Distinct().Take(PreviewLookupLimit).ToListAsync(ct))
                candidateDeviceIds.Add(id);
            // TOPdesk names are stored as entered: any case, possibly with a domain.
            foreach (var d in await db.Devices.AsNoTracking()
                .Where(d => d.TopdeskName != null
                    && (EF.Functions.ILike(d.TopdeskName, full, "\\") || EF.Functions.ILike(d.TopdeskName, full + ".%", "\\")
                        || EF.Functions.ILike(d.TopdeskName, pattern, "\\") || EF.Functions.ILike(d.TopdeskName, pattern + ".%", "\\")
                        || prefix && EF.Functions.ILike(d.TopdeskName, pattern + "%", "\\")))
                .Select(d => d.Id).Take(PreviewLookupLimit).ToListAsync(ct))
                candidateDeviceIds.Add(d);
            // And the hostname field of the asset, which the full index reads as well: the asset name is often an
            // inventory number. Same comparisons as for the name, only in the fields mapped as hostname.
            var hostFields = FieldIds(FieldKeys.Hostname);
            var (fullDomain, patternDomain, patternPrefix) = (full + ".%", pattern + ".%", prefix ? pattern + "%" : pattern);
            foreach (var d in await db.Database.SqlQuery<Guid>($"""
                    SELECT d.id AS "Value" FROM devices d
                    WHERE d.topdesk_read_at IS NOT NULL AND EXISTS (
                        SELECT 1 FROM unnest({hostFields}) AS f(id)
                        WHERE d.topdesk_fields_json ->> f.id ILIKE {full} ESCAPE '\' OR d.topdesk_fields_json ->> f.id ILIKE {fullDomain} ESCAPE '\'
                           OR d.topdesk_fields_json ->> f.id ILIKE {pattern} ESCAPE '\' OR d.topdesk_fields_json ->> f.id ILIKE {patternDomain} ESCAPE '\'
                           OR d.topdesk_fields_json ->> f.id ILIKE {patternPrefix} ESCAPE '\')
                    LIMIT {PreviewLookupLimit}
                    """).ToListAsync(ct))
                candidateDeviceIds.Add(d);
        }
        var uuids = incoming.Ids.SmbiosUuid is { } u ? UuidNormalizer.Variants(u).ToList() : [];
        if (uuids.Count > 0)
        {
            foreach (var id in await db.SourceRecords.AsNoTracking()
                .Where(r => r.DeviceId != null && !r.IsDeleted && r.SmbiosUuid != null && uuids.Contains(r.SmbiosUuid))
                .Select(r => r.DeviceId!.Value).Distinct().ToListAsync(ct))
                candidateDeviceIds.Add(id);
        }
        // Anchors are normalized with dashes; source record IDs are stored as the source sends them (a Falcon AID has none).
        var anchorIds = facts.Anchors.Where(a => a.Type != AnchorType.SmbiosUuid)
            .SelectMany(a => new[] { a.Value, a.Value.Replace("-", "", StringComparison.Ordinal) }).Distinct().ToList();
        if (anchorIds.Count > 0)
        {
            foreach (var id in await db.SourceRecords.AsNoTracking()
                .Where(r => r.DeviceId != null && !r.IsDeleted && anchorIds.Contains(r.RecordId.ToLower()))
                .Select(r => r.DeviceId!.Value).Distinct().ToListAsync(ct))
                candidateDeviceIds.Add(id);
        }
        var macRows = facts.CandidateMacs.Count > 0
            ? await db.MacEntries.AsNoTracking().Where(m => facts.CandidateMacs.Contains(m.Mac)).ToListAsync(ct)
            : [];
        foreach (var m in macRows) candidateDeviceIds.Add(m.DeviceId);

        // Also check devices whose TOPdesk asset holds the serial directly (assets not yet linked to any source record).
        // Compared as the matcher does (upper case, letters and digits only) with the stored, indexed form of the
        // serial number (TopdeskSerial).
        if (facts.Serial is { } tdSerial)
        {
            var basis = await db.Settings.AsNoTracking().Where(s => s.Key == TopdeskSerial.BasisKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
            var stored = Json.TryRead<TopdeskSerial.Basis>(basis)?.Hash == TopdeskSerial.BasisOf(mapping);
            if (stored)
                foreach (var id in await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && d.TopdeskSerial == tdSerial)
                             .Select(d => d.Id).Take(PreviewLookupLimit).ToListAsync(ct))
                    candidateDeviceIds.Add(id);
            // The scan over the fields of the assets remains for what has no stored value: devices not read since the
            // column exists (none after the first full read), and every device while the mapping differs from the one
            // the values were computed with (until the next run). Only the fields mapped as serial number are read,
            // never the whole JSON document as text.
            var serialFields = SerialFieldIds();
            var scan = stored
                ? db.Database.SqlQuery<Guid>($"""
                    SELECT d.id AS "Value" FROM devices d
                    WHERE d.topdesk_serial IS NULL AND d.topdesk_read_at IS NOT NULL AND EXISTS (
                        SELECT 1 FROM unnest({serialFields}) AS f(id)
                        WHERE upper(regexp_replace(d.topdesk_fields_json ->> f.id, '[^[:alnum:]]', '', 'g')) = {tdSerial})
                    LIMIT {PreviewLookupLimit}
                    """)
                : db.Database.SqlQuery<Guid>($"""
                    SELECT d.id AS "Value" FROM devices d
                    WHERE d.topdesk_read_at IS NOT NULL AND EXISTS (
                        SELECT 1 FROM unnest({serialFields}) AS f(id)
                        WHERE upper(regexp_replace(d.topdesk_fields_json ->> f.id, '[^[:alnum:]]', '', 'g')) = {tdSerial})
                    LIMIT {PreviewLookupLimit}
                    """);
            foreach (var id in await scan.ToListAsync(ct)) candidateDeviceIds.Add(id);
        }

        if (candidateDeviceIds.Count == 0) return new MatchIndex([], []);
        var ids = candidateDeviceIds.ToList();
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && ids.Contains(d.Id)).ToListAsync(ct);
        var linked = await db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && !r.NeedsRevalidation && r.SupersededBy == null)
            .Select(r => new LinkedPreviewRow(r.DeviceId, r.NormalizedJson, r.Serial, r.Manufacturer, r.Hostname))
            .ToListAsync(ct);
        // Only the options of the fields read below: this runs for every upload of a pending agent.
        var optionFields = devices.Select(d => d.TemplateKey).Distinct()
            .SelectMany(t => EvidenceFields.Select(key => mapping.FieldId(t, key))).Distinct(StringComparer.Ordinal).ToList();
        return BuildIndexFrom(devices, linked, macRows, await OptionNamesAsync(db, optionFields, ct), now);
    }

    /// <summary>The TOPdesk fields <see cref="BuildIndexFrom"/> reads as matching evidence.</summary>
    private static readonly string[] EvidenceFields = [FieldKeys.Serial, FieldKeys.Manufacturer, FieldKeys.Hostname, FieldKeys.Model, FieldKeys.OsName];

    /// <summary>Most devices one lookup of a preview adds to its index (a real machine matches one or two).</summary>
    private const int PreviewLookupLimit = 50;

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>The TOPdesk field IDs that hold the serial number, over all templates.</summary>
    private string[] SerialFieldIds() => FieldIds(FieldKeys.Serial);

    /// <summary>The TOPdesk field IDs a merged field is mapped to, over all templates.</summary>
    private string[] FieldIds(string fieldKey) => mapping.HardwareTemplates.Select(t => mapping.FieldId(t.Key, fieldKey))
        .Append(mapping.FieldId(null, fieldKey))
        .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Names of the TOPdesk dropdown options, per field ID and option ID. A dropdown field of an asset is stored with
    /// the ID of its option (a UUID in TOPdesk), while the sources report the name ("HP"): compared without this
    /// translation, every device with a dropdown manufacturer would contradict its own records.
    /// </summary>
    private static async Task<Dictionary<string, Dictionary<string, string>>> OptionNamesAsync(TopFeedDbContext db, List<string>? fieldIds, CancellationToken ct)
    {
        var options = db.TopdeskOptions.AsNoTracking();
        if (fieldIds is not null) options = options.Where(o => fieldIds.Contains(o.FieldId));
        return (await options.Select(o => new { o.FieldId, o.OptionId, o.Name }).ToListAsync(ct))
            .GroupBy(o => o.FieldId, StringComparer.Ordinal).ToDictionary(g => g.Key,
                g => g.GroupBy(o => o.OptionId, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);
    }

    private sealed record LinkedPreviewRow(Guid? DeviceId, string NormalizedJson, string? Serial, string? Manufacturer, string? Hostname);

    public async Task<MatchIndex> BuildIndexAsync(TopFeedDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).ToListAsync(ct);
        var linked = await db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && !r.NeedsRevalidation && r.SupersededBy == null)
            .Select(r => new LinkedPreviewRow(r.DeviceId, r.NormalizedJson, r.Serial, r.Manufacturer, r.Hostname))
            .ToListAsync(ct);
        var macRows = await db.MacEntries.AsNoTracking().ToListAsync(ct);
        return BuildIndexFrom(devices, linked, macRows, await OptionNamesAsync(db, null, ct), now);
    }

    private MatchIndex BuildIndexFrom(List<DeviceEntity> devices, List<LinkedPreviewRow> linked, List<MacEntryEntity> macRows,
        Dictionary<string, Dictionary<string, string>> optionNames, DateTimeOffset now)
    {
        var byDevice = linked.GroupBy(l => l.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());

        var snapshots = new List<DeviceSnapshot>(devices.Count);
        foreach (var d in devices)
        {
            var tdFields = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? new();
            var merged = Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? new();
            // Values from a name-only link (Active Directory) would confirm the very link they came from.
            string? M(string k) => merged.TryGetValue(k, out var f) && !f.ByName ? f.Value : null;
            // The value of a TOPdesk field as text: for a dropdown field the name of its option instead of the option ID.
            string? Td(string key)
            {
                var fieldId = mapping.FieldId(d.TemplateKey, key);
                var value = tdFields.GetValueOrDefault(fieldId);
                return value is not null && optionNames.GetValueOrDefault(fieldId)?.GetValueOrDefault(value.Trim()) is { } name ? name : value;
            }

            var serials = new List<(string?, string)>();
            var tdSerial = SerialNormalizer.Normalize(Td(FieldKeys.Serial), settings.SerialBlocklist);
            var manufacturer = ManufacturerNormalizer.Normalize(Td(FieldKeys.Manufacturer) ?? M(FieldKeys.Manufacturer));
            if (tdSerial is not null) serials.Add((manufacturer, tdSerial));
            var anchors = new List<(AnchorType, string)>();
            var hostnames = new List<string>();
            foreach (var h in new[] { Td(FieldKeys.Hostname), d.TopdeskName })
            {
                var n = HostnameNormalizer.Normalize(h);
                if (n is not null) hostnames.Add(n);
            }
            var ips = new List<(string, DateTimeOffset)>();
            var macAddresses = new List<string>();
            foreach (var l in byDevice.GetValueOrDefault(d.Id) ?? [])
            {
                var rec = Json.Read<SourceRecord>(l.NormalizedJson);
                var facts = RecordFacts.From(rec, settings);
                if (facts.Serial is not null && !serials.Any(s => s.Item2 == facts.Serial)) serials.Add((facts.Manufacturer ?? manufacturer, facts.Serial));
                anchors.AddRange(facts.Anchors);
                if (facts.Hostname is not null) hostnames.Add(facts.Hostname);
                ips.AddRange(facts.Attributes.RecentIps);
                macAddresses.AddRange(facts.CandidateMacs);
            }

            snapshots.Add(new DeviceSnapshot
            {
                DeviceId = d.Id,
                TopdeskName = d.TopdeskName,
                IsActive = !d.TopdeskArchived && (d.TopdeskStatus is null || inUseStatuses.Contains(d.TopdeskStatus)),
                IgnoreDynamicSync = d.IgnoreDynamicSync,
                Serials = serials,
                Anchors = anchors.Distinct().ToList(),
                Hostnames = hostnames.Distinct().ToList(),
                LastStrongSeen = d.LastStrongSeenAt,
                Attributes = new DeviceAttributes
                {
                    Manufacturer = manufacturer,
                    ModelFamily = settings.ModelNames.Family(manufacturer, M(FieldKeys.Model) ?? Td(FieldKeys.Model)),
                    ModelNumber = LenovoModels.Number(manufacturer, M(FieldKeys.ModelNumber) ?? M(FieldKeys.Model)) ?? LenovoModels.Number(manufacturer, Td(FieldKeys.Model)),
                    OsFamily = OsNormalizer.Family(M(FieldKeys.OsName) ?? Td(FieldKeys.OsName)),
                    OsBuild = OsNormalizer.Build(M(FieldKeys.OsBuild) ?? M(FieldKeys.OsVersion)),
                    Domain = M(FieldKeys.Domain)?.ToLowerInvariant(),
                    OuPath = M(FieldKeys.OuPath)?.ToLowerInvariant(),
                    PrimaryUser = M(FieldKeys.PrimaryUser)?.ToLowerInvariant(),
                    LastLoggedOnUser = M(FieldKeys.LastLoggedOnUser)?.ToLowerInvariant(),
                    RamMb = long.TryParse(M(FieldKeys.RamMb), out var ram) ? ram : null,
                    DiskTotalGb = long.TryParse(M(FieldKeys.DiskTotalGb), out var disk) ? disk : null,
                    Cpu = M(FieldKeys.Cpu)?.ToUpperInvariant(),
                    RecentIps = ips,
                    Macs = macAddresses.Distinct().ToList(),
                },
            });
        }

        var inScope = devices.Select(d => d.Id).ToHashSet();
        var macs = macRows.GroupBy(m => m.Mac).Select(g =>
        {
            var recent = g.Where(m => now - m.LastSeenAt <= TimeSpan.FromDays(90)).ToList();
            var shared = recent.Select(m => m.DeviceId).Distinct().Count() > 1 && !g.All(m => m.ClearedShared);
            var current = recent.OrderByDescending(m => m.LastSeenAt).FirstOrDefault() ?? g.First();
            return new MacIndexEntry(g.Key, recent.Select(m => m.DeviceId).Where(inScope.Contains).ToHashSet(), current.FirstSeenAt, shared);
        });
        return new MatchIndex(snapshots, macs);
    }

    /// <summary>The model of a record as people know it: with the name for a model number of Lenovo.</summary>
    private string? ReadableModel(SourceRecord r) => settings.ModelNames.Readable(r.Ids.Manufacturer ?? r.Field(FieldKeys.Manufacturer), r.Field(FieldKeys.Model));

    /// <summary>Groups unlinked, cluster-eligible records into one cluster per physical machine (union-find over shared keys).</summary>
    private async Task<int> RebuildClustersAsync(TopFeedDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var unlinked = await db.SourceRecords
            .Where(r => r.DeviceId == null && !r.IsDeleted && !r.IdentityUnstable && r.MatchOutcome != "OutOfScope")
            .ToListAsync(ct);
        var recs = unlinked.Select(e => (Entity: e, Record: Json.Read<SourceRecord>(e.NormalizedJson))).ToList();
        var parent = Enumerable.Range(0, recs.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[b] = a; }

        var keyOwner = new Dictionary<string, int>();
        var facts = recs.Select(r => RecordFacts.From(r.Record, settings)).ToList();
        for (var i = 0; i < recs.Count; i++)
        {
            var f = facts[i];
            var keys = new List<string>();
            if (f.Serial is not null) keys.Add("s:" + f.Serial);
            keys.AddRange(f.Anchors.Select(a => $"a:{a.Type}:{a.Value}"));
            if (recs[i].Record.Ids.SmbiosUuid is { } u) keys.AddRange(UuidNormalizer.Variants(u).Select(v => "u:" + v));
            if (recs[i].Record.Source is SourceKind.PushAgent or SourceKind.VCenter or SourceKind.Azure) keys.AddRange(f.CandidateMacs.Select(m => "m:" + m));
            foreach (var k in keys)
            {
                if (keyOwner.TryGetValue(k, out var j)) Union(i, j); else keyOwner[k] = i;
            }
        }

        // Records without a serial number from sources that know a device only by name (AD, Splashtop) join the group with the same hostname. Two records
        // with hardware identifiers are never joined by name alone, because names are reused. A default name
        // (DESKTOP-XXXXXXX, localhost) is nobody's name: it joins nothing.
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < recs.Count; i++)
            if ((SourceCapabilities.For(recs[i].Record.Source).HasHardwareIdentifiers || facts[i].Serial is not null) && facts[i].Hostname is { } h
                && !HostnameNormalizer.IsBlocked(h, settings.HostnameBlocklist))
                byName.TryAdd(h, i);
        // A Splashtop computer joins by the same name only together with the same MAC address, as it links to a device.
        var macsOf = new Dictionary<int, HashSet<string>>();
        for (var i = 0; i < recs.Count; i++)
        {
            if (!macsOf.TryGetValue(Find(i), out var set)) macsOf[Find(i)] = set = new(StringComparer.Ordinal);
            set.UnionWith(facts[i].ReportedMacs);
        }
        for (var i = 0; i < recs.Count; i++)
        {
            if (SourceCapabilities.For(recs[i].Record.Source).HasHardwareIdentifiers || facts[i].Serial is not null || facts[i].Hostname is not { } h
                || HostnameNormalizer.IsBlocked(h, settings.HostnameBlocklist)) continue;
            if (!byName.TryGetValue(h, out var j)) { byName[h] = i; continue; }
            if (SourceCapabilities.For(recs[i].Record.Source).NameNeedsMac || SourceCapabilities.For(recs[j].Record.Source).NameNeedsMac)
            {
                var theirs = macsOf.GetValueOrDefault(Find(j));
                if (theirs is null || !facts[i].ReportedMacs.Any(theirs.Contains)) continue;
            }
            var (ri, rj) = (Find(i), Find(j));
            Union(i, j); // rj joins ri, and so do its MAC addresses
            if (ri != rj && macsOf.Remove(rj, out var moved)) macsOf[ri].UnionWith(moved);
        }

        var keysInUse = unlinked.Select(r => $"{r.IntegrationId}:{r.RecordId}").ToArray();
        var memberOf = unlinked.Where(r => r.ClusterId != null).Select(r => r.ClusterId!.Value).Distinct().ToArray();
        var clusters = await db.UnknownClusters.Where(c => !c.Resolved || keysInUse.Contains(c.ClusterKey) || memberOf.Contains(c.Id)).ToListAsync(ct);
        // Clusters for which a TOPdesk asset is being created or was created after this run started (ClusterClaim): the
        // run may have read TOPdesk without the asset, so the records still look unknown. Such a cluster stays resolved
        // and keeps its records; opened again, a second asset could be created for the same machine. Read after the
        // clusters: a claim is committed together with "resolved", so every claimed cluster seen above has its claim here.
        var claimRows = await db.Settings.AsNoTracking().Where(x => x.Key.StartsWith(ClusterClaim.KeyPrefix))
            .Select(x => new { x.Key, x.ValueJson }).ToListAsync(ct);
        var clock = DateTimeOffset.UtcNow;
        var held = claimRows.Where(x => Json.TryRead<ClusterClaim>(x.ValueJson)?.Holds(now, clock) == true)
            .Select(x => Guid.TryParseExact(x.Key[ClusterClaim.KeyPrefix.Length..], "N", out var id) ? id : Guid.Empty).ToHashSet();
        var settled = claimRows.Select(x => x.Key).Where(k => !held.Contains(Guid.TryParseExact(k[ClusterClaim.KeyPrefix.Length..], "N", out var id) ? id : Guid.Empty)).ToList();
        var byId = clusters.Where(c => !c.Resolved || held.Contains(c.Id)).ToDictionary(c => c.Id);
        var byKey = clusters.ToDictionary(c => c.ClusterKey);
        var touched = new HashSet<Guid>();
        foreach (var group in Enumerable.Range(0, recs.Count).GroupBy(Find))
        {
            var members = group.Select(i => recs[i]).ToList();
            // Every source may open a cluster: a device that is anywhere but not in TOPdesk is an unknown device.
            if (!members.Any(m => SourceCapabilities.For(m.Record.Source).CanCreateCluster)) continue;
            var best = members.OrderBy(m => m.Record.Source switch
            {
                SourceKind.PushAgent => 0, SourceKind.VCenter or SourceKind.Azure => 1, SourceKind.Intune => 2, SourceKind.CrowdStrike or SourceKind.SentinelOne => 3, _ => 9,
            }).First();
            var key = members.Select(m => $"{m.Entity.IntegrationId}:{m.Entity.RecordId}").Order(StringComparer.Ordinal).First();
            var existing = members.Select(m => byId.GetValueOrDefault(m.Entity.ClusterId ?? Guid.Empty))
                .FirstOrDefault(c => c != null && !touched.Contains(c.Id)) ?? byKey.GetValueOrDefault(key);
            if (existing == null || touched.Contains(existing.Id))
            {
                // A split can leave one group with a key already used by the other.
                if (existing != null) key = $"{key}:{Guid.CreateVersion7():N}";
                existing = new UnknownClusterEntity { Id = Guid.CreateVersion7(), ClusterKey = key, FirstSeenAt = members.Min(m => m.Entity.FirstSeenAt) };
                db.UnknownClusters.Add(existing);
                byKey.Add(key, existing);
            }
            else if (existing.Resolved && !held.Contains(existing.Id))
            {
                existing.Resolved = false;
                existing.FirstSeenAt = members.Min(m => m.Entity.FirstSeenAt);
            }
            var cls = DeviceClassifier.Classify(best.Record);
            existing.Hostname = members.Select(m => m.Entity.Hostname).FirstOrDefault(h => h is not null);
            existing.Serial = members.Select(m => m.Entity.Serial).FirstOrDefault(s => s is not null);
            // All records of the machine count for template routing, the best one first.
            var ordered = members.OrderBy(m => m.Entity == best.Entity ? 0 : 1).ToList();
            IReadOnlyList<string> Values(string field) => field == RuleFields.Source
                ? ordered.Select(m => m.Record.Source.ToString()).Distinct().ToList()
                : ordered.Select(m => field == FieldKeys.Model ? ReadableModel(m.Record) : TemplateAssignment.ValueOf(m.Record, field))
                    .OfType<string>().Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var choice = mapping.Choose(Values, cls);
            existing.SuggestedTemplate = choice.Template?.Key;
            existing.Sources = string.Join(", ", members.Select(m => m.Entity.Source).Distinct().Order());
            existing.LastSeenAt = members.Max(m => m.Entity.LastSeenAt ?? m.Entity.LastReceivedAt);
            existing.DetailsJson = Json.Write(new
            {
                Model = ReadableModel(best.Record), Manufacturer = best.Record.Ids.Manufacturer ?? best.Record.Field(FieldKeys.Manufacturer),
                Os = best.Record.Field(FieldKeys.OsName), User = best.Record.Field(FieldKeys.PrimaryUser) ?? best.Record.Field(FieldKeys.LastLoggedOnUser),
                VmName = ordered.Select(m => m.Record.Field(FieldKeys.VmName)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                Macs = members.SelectMany(m => m.Record.Adapters.Select(a => a.Mac)).Distinct(),
                Records = members.Select(m => new { m.Entity.Source, m.Entity.RecordId, m.Entity.MatchReason }),
                Hints = members.Select(m => m.Entity.MatchReason).Where(x => x is not null).Distinct(),
                TemplateReason = choice.Reason,
            });
            foreach (var m in members) m.Entity.ClusterId = existing.Id;
            touched.Add(existing.Id);
        }
        foreach (var c in clusters.Where(c => !touched.Contains(c.Id))) c.Resolved = true;
        await db.SaveChangesAsync(ct);
        if (settled.Count > 0) await db.Settings.Where(x => settled.Contains(x.Key)).ExecuteDeleteAsync(ct);
        return touched.Count(id => !held.Contains(id));
    }
}
