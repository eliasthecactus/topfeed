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

    public async Task<MatchStats> RunAsync(TopFeedDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        int processed = 0, linked = 0, weak = 0, conflicts = 0, candidates = 0, unmatched = 0, oos = 0;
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
        await MarkSupersededAsync(db, ct);
        await SeedMacsAsync(db, settings.MacOuiBlocklist, now, ct);
        await db.SaveChangesAsync(ct);
        // Several passes: a record linked in pass 1 contributes its anchors, so records of other sources can link in pass 2.
        for (var pass = 0; pass < 3; pass++)
        {
            var pending = await db.SourceRecords.Where(r => r.NeedsMatch && !r.IsDeleted).ToListAsync(ct);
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
                if (e.DeviceId is { } id && index.Get(id) == null)
                {
                    e.NeedsMatch = false;
                    continue;
                }
                // Manual decisions (link or unlink) hold while the record's identity is unchanged.
                if (e.ManualIdentityHash is { } pin)
                {
                    if (pin == IdentityOf(e)) { e.NeedsMatch = false; continue; }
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
        await db.SourceRecords.Where(r => r.NeedsMatch).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, false), ct);
        var clusters = await RebuildClustersAsync(db, now, ct);
        return new MatchStats(processed, linked, weak, conflicts, candidates, unmatched, oos, clusters);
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

    /// <summary>Newer records of the same integration linked to the same device supersede older ones (reimage, re-enrolment).</summary>
    private static async Task MarkSupersededAsync(TopFeedDbContext db, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var linked = await db.SourceRecords.Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink).ToListAsync(ct);
        foreach (var g in linked.GroupBy(r => (r.DeviceId, r.IntegrationId)))
        {
            var ordered = g.OrderByDescending(r => r.LastSeenAt ?? DateTimeOffset.MinValue).ThenByDescending(r => r.FirstSeenAt).ToList();
            if (ordered[0].SupersededBy != null || ordered.Skip(1).Any(x => x.SupersededBy != ordered[0].Id))
            {
                var d = await db.Devices.FindAsync([ordered[0].DeviceId!.Value], ct);
                if (d != null) d.Dirty = true;
            }
            ordered[0].SupersededBy = null;
            foreach (var old in ordered.Skip(1)) old.SupersededBy = ordered[0].Id;
        }
    }

    /// <summary>MACs from classifying sources (push agent onboard adapters, vCenter vNICs) seed the MAC index.</summary>
    private static async Task SeedMacsAsync(TopFeedDbContext db, IReadOnlySet<string> ouiBlocklist, DateTimeOffset now, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var linked = await db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && r.SupersededBy == null && !r.NeedsRevalidation && (r.Source == "PushAgent" || r.Source == "VCenter"))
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
            var lookup = HostnameNormalizer.LookupKey(host);
            foreach (var id in await db.SourceRecords.AsNoTracking()
                .Where(r => r.DeviceId != null && !r.IsDeleted && r.Hostname != null && r.Hostname.StartsWith(lookup))
                .Select(r => r.DeviceId!.Value).Distinct().ToListAsync(ct))
                candidateDeviceIds.Add(id);
            foreach (var d in await db.Devices.AsNoTracking()
                .Where(d => d.TopdeskName != null && EF.Functions.ILike(d.TopdeskName, lookup + "%"))
                .Select(d => d.Id).ToListAsync(ct))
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

        // Also check devices whose TOPdesk JSON holds the serial directly (assets not yet linked to any source record).
        if (facts.Serial is not null)
        {
            static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var rawSerial = (incoming.Ids.Serial ?? incoming.Field(FieldKeys.Serial))?.Trim();
            var pat1 = "%" + EscapeLike(facts.Serial) + "%";
            var pat2 = !string.IsNullOrEmpty(rawSerial) && !string.Equals(rawSerial, facts.Serial, StringComparison.OrdinalIgnoreCase)
                ? "%" + EscapeLike(rawSerial) + "%"
                : pat1;
            var tdSerialMatches = await db.Database
                .SqlQuery<Guid>($"""
                    SELECT id AS "Value" FROM devices
                    WHERE topdesk_fields_json IS NOT NULL
                      AND (topdesk_fields_json::text ILIKE {pat1} ESCAPE '\' OR topdesk_fields_json::text ILIKE {pat2} ESCAPE '\')
                    LIMIT 50
                    """)
                .ToListAsync(ct);
            foreach (var id in tdSerialMatches) candidateDeviceIds.Add(id);
        }

        if (candidateDeviceIds.Count == 0) return new MatchIndex([], []);
        var ids = candidateDeviceIds.ToList();
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && ids.Contains(d.Id)).ToListAsync(ct);
        var linked = await db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && !r.IsDeleted && r.MatchOutcome != "Conflict" && !r.IsWeakLink && !r.IdentityUnstable && !r.NeedsRevalidation && r.SupersededBy == null)
            .Select(r => new LinkedPreviewRow(r.DeviceId, r.NormalizedJson, r.Serial, r.Manufacturer, r.Hostname))
            .ToListAsync(ct);
        return BuildIndexFrom(devices, linked, macRows, now);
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
        return BuildIndexFrom(devices, linked, macRows, now);
    }

    private MatchIndex BuildIndexFrom(List<DeviceEntity> devices, List<LinkedPreviewRow> linked, List<MacEntryEntity> macRows, DateTimeOffset now)
    {
        var byDevice = linked.GroupBy(l => l.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());

        var snapshots = new List<DeviceSnapshot>(devices.Count);
        foreach (var d in devices)
        {
            var tdFields = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? new();
            var merged = Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? new();
            // Values from a name-only link (Active Directory) would confirm the very link they came from.
            string? M(string k) => merged.TryGetValue(k, out var f) && !f.ByName ? f.Value : null;
            var kind = Enum.TryParse<TemplateKind>(d.TemplateKind, out var tk) ? tk : TemplateKind.Computer;
            string? Td(string key) => tdFields.GetValueOrDefault(mapping.FieldId(d.TemplateKey, kind, key));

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
            foreach (var l in byDevice.GetValueOrDefault(d.Id) ?? [])
            {
                var rec = Json.Read<SourceRecord>(l.NormalizedJson);
                var facts = RecordFacts.From(rec, settings);
                if (facts.Serial is not null && !serials.Any(s => s.Item2 == facts.Serial)) serials.Add((facts.Manufacturer ?? manufacturer, facts.Serial));
                anchors.AddRange(facts.Anchors);
                if (facts.Hostname is not null) hostnames.Add(facts.Hostname);
                ips.AddRange(facts.Attributes.RecentIps);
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
                    ModelFamily = ModelNormalizer.Family(M(FieldKeys.Model) ?? Td(FieldKeys.Model)),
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
            if (recs[i].Record.Source is SourceKind.PushAgent or SourceKind.VCenter) keys.AddRange(f.CandidateMacs.Select(m => "m:" + m));
            foreach (var k in keys)
            {
                if (keyOwner.TryGetValue(k, out var j)) Union(i, j); else keyOwner[k] = i;
            }
        }

        // Sources that know a device only by name (AD, Splashtop) join the group with the same hostname. Two records
        // with hardware identifiers are never joined by name alone, because names are reused.
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < recs.Count; i++)
            if (SourceCapabilities.For(recs[i].Record.Source).HasHardwareIdentifiers && facts[i].Hostname is { } h)
                byName.TryAdd(h, i);
        for (var i = 0; i < recs.Count; i++)
        {
            if (SourceCapabilities.For(recs[i].Record.Source).HasHardwareIdentifiers || facts[i].Hostname is not { } h) continue;
            if (byName.TryGetValue(h, out var j)) Union(i, j); else byName[h] = i;
        }

        var keysInUse = unlinked.Select(r => $"{r.IntegrationId}:{r.RecordId}").ToArray();
        var clusters = await db.UnknownClusters.Where(c => !c.Resolved || keysInUse.Contains(c.ClusterKey)).ToListAsync(ct);
        var byId = clusters.Where(c => !c.Resolved).ToDictionary(c => c.Id);
        var byKey = clusters.ToDictionary(c => c.ClusterKey);
        var touched = new HashSet<Guid>();
        foreach (var group in Enumerable.Range(0, recs.Count).GroupBy(Find))
        {
            var members = group.Select(i => recs[i]).ToList();
            // Every source may open a cluster: a device that is anywhere but not in TOPdesk is an unknown device.
            if (!members.Any(m => SourceCapabilities.For(m.Record.Source).CanCreateCluster)) continue;
            var best = members.OrderBy(m => m.Record.Source switch
            {
                SourceKind.PushAgent => 0, SourceKind.VCenter => 1, SourceKind.Intune => 2, SourceKind.CrowdStrike => 3, _ => 9,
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
            else if (existing.Resolved)
            {
                existing.Resolved = false;
                existing.FirstSeenAt = members.Min(m => m.Entity.FirstSeenAt);
            }
            var cls = DeviceClassifier.Classify(best.Record);
            existing.Hostname = members.Select(m => m.Entity.Hostname).FirstOrDefault(h => h is not null);
            existing.Serial = members.Select(m => m.Entity.Serial).FirstOrDefault(s => s is not null);
            // All records of the machine count for the assignment rules, the best one first.
            var ordered = members.OrderBy(m => m.Entity == best.Entity ? 0 : 1).ToList();
            IReadOnlyList<string> Values(string field) => field == RuleFields.Source
                ? ordered.Select(m => m.Record.Source.ToString()).Distinct().ToList()
                : ordered.Select(m => field == FieldKeys.Manufacturer ? m.Record.Ids.Manufacturer ?? m.Record.Field(field) : m.Record.Field(field))
                    .OfType<string>().Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var choice = mapping.Choose(Values, cls);
            existing.SuggestedTemplate = choice.Template?.Key;
            existing.Sources = string.Join(", ", members.Select(m => m.Entity.Source).Distinct().Order());
            existing.LastSeenAt = members.Max(m => m.Entity.LastSeenAt ?? m.Entity.LastReceivedAt);
            existing.DetailsJson = Json.Write(new
            {
                Model = best.Record.Field(FieldKeys.Model), Manufacturer = best.Record.Ids.Manufacturer ?? best.Record.Field(FieldKeys.Manufacturer),
                Os = best.Record.Field(FieldKeys.OsName), User = best.Record.Field(FieldKeys.PrimaryUser) ?? best.Record.Field(FieldKeys.LastLoggedOnUser),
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
        return touched.Count;
    }
}
