using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record UpsertStats(int Returned, int New, int Changed, int Missing, int Deleted, bool DeletionGuardTriggered);

/// <summary>Stores normalized source records (spec 4.2, 6.4, 5.6).</summary>
public static class RecordStore
{
    /// <summary>Fills identifier fields (serial, manufacturer, hostname) into the field map so they can be mastered.</summary>
    public static SourceRecord Enrich(SourceRecord r)
    {
        var fields = new Dictionary<string, FieldValue>(r.Fields, StringComparer.Ordinal);
        void Put(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !fields.ContainsKey(key)) fields[key] = new FieldValue(value.Trim());
        }
        var serial = SerialNormalizer.Normalize(r.Ids.Serial);
        if (serial is not null) Put(FieldKeys.Serial, r.Ids.Serial);
        Put(FieldKeys.Manufacturer, r.Ids.Manufacturer);
        var host = HostnameNormalizer.Normalize(r.Ids.Hostname);
        if (host is not null) Put(FieldKeys.Hostname, host.ToUpperInvariant());
        var integration = string.IsNullOrEmpty(r.IntegrationId) ? r.Source.ToString() : r.IntegrationId;
        return r with { Fields = fields, IntegrationId = integration };
    }

    /// <summary>
    /// Records stored per round: only the stored records of a round are loaded and tracked, then saved and let go of.
    /// A source with 50'000 records would otherwise be held in memory with every software list at once.
    /// </summary>
    internal static int BatchSize { get; set; } = 500;

    /// <param name="isFullSnapshot">True for pull sources returning the complete set; false for push ingest.</param>
    /// <param name="isComplete">False when the adapter reported missing pages (never delete then).</param>
    /// <remarks>
    /// All or nothing: the rounds run in one transaction (the caller's, if it has one). The stored records are not
    /// tracked by <paramref name="db"/> afterwards.
    /// </remarks>
    public static async Task<UpsertStats> UpsertAsync(
        TopFeedDbContext db, string integrationId, IReadOnlyList<SourceRecord> incoming, bool isFullSnapshot, bool isComplete,
        MatchSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var valueRules = await ValueRuleService.LoadRulesAsync(db, ct);
        int created = 0, changed = 0, missing = 0, deleted = 0;
        var seen = new HashSet<string>();
        var dirtyDevices = new HashSet<Guid>();
        // The first record of an ID wins, as before.
        var distinct = incoming.Where(raw => seen.Add(raw.RecordId)).ToList();
        var guard = false;
        var batch = new Dictionary<string, SourceRecordEntity>();

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            foreach (var round in distinct.Chunk(Math.Max(1, BatchSize)))
            {
                var ids = round.Select(r => r.RecordId).ToList();
                batch = await db.SourceRecords.Where(r => r.IntegrationId == integrationId && ids.Contains(r.RecordId)).ToDictionaryAsync(r => r.RecordId, ct);
                foreach (var raw in round) Store(raw, batch);
                await db.SaveChangesAsync(ct);
                foreach (var e in batch.Values) db.Entry(e).State = EntityState.Detached;
                batch.Clear();
            }

            if (isFullSnapshot)
            {
                // A full snapshot shows which records are missing: every stored record of the integration that is not
                // deleted and was not returned. Only what the decision needs is read, not the records themselves.
                var active = await db.SourceRecords.AsNoTracking().Where(r => r.IntegrationId == integrationId && !r.IsDeleted)
                    .Select(r => new { r.Id, r.RecordId, r.DeviceId, r.MissingRuns }).ToListAsync(ct);
                var activeBefore = active.Count;
                var missingRecords = active.Where(x => !seen.Contains(x.RecordId)).ToList();
                missing = missingRecords.Count;
                // Deletion guard: complete run and at most 5 % fewer records; otherwise wait for 2 consecutive confirmations.
                var bigDrop = activeBefore > 0 && missing > Math.Max(1, activeBefore * 0.05);
                guard = !isComplete || bigDrop;
                if (isComplete && missing > 0)
                {
                    var remove = missingRecords.Where(m => !bigDrop || m.MissingRuns + 1 >= 2).ToList();
                    var removeIds = remove.Select(m => m.Id).ToHashSet();
                    deleted = remove.Count;
                    foreach (var m in remove) if (m.DeviceId is { } d) dirtyDevices.Add(d);
                    foreach (var chunk in missingRecords.Select(m => m.Id).Chunk(1000))
                        await db.SourceRecords.Where(r => chunk.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.MissingRuns, r => r.MissingRuns + 1), ct);
                    foreach (var chunk in removeIds.Chunk(1000))
                        await db.SourceRecords.Where(r => chunk.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true), ct);
                    // Copies the context may still track from before this call are brought in line (see DeviceDirty).
                    foreach (var m in missingRecords)
                    {
                        if (db.SourceRecords.Local.FindEntry(m.Id) is not { } tracked) continue;
                        tracked.Entity.MissingRuns = m.MissingRuns + 1;
                        tracked.Property(x => x.MissingRuns).OriginalValue = m.MissingRuns + 1;
                        if (!removeIds.Contains(m.Id)) continue;
                        tracked.Entity.IsDeleted = true;
                        tracked.Property(x => x.IsDeleted).OriginalValue = true;
                    }
                }
            }

            if (dirtyDevices.Count > 0)
            {
                var ids = dirtyDevices.ToList();
                await DeviceDirty.MarkAsync(db, db.Devices.Where(d => ids.Contains(d.Id)), d => dirtyDevices.Contains(d.Id), "source data changed", ct);
            }
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        catch
        {
            // Nothing of a failed call may reach the database with a later save of the same context.
            foreach (var e in batch.Values) db.Entry(e).State = EntityState.Detached;
            throw;
        }
        return new UpsertStats(incoming.Count, created, changed, missing, deleted, guard);

        void Store(SourceRecord raw, Dictionary<string, SourceRecordEntity> existing)
        {
            var enriched = Enrich(raw with { IntegrationId = integrationId });
            var (r, ruleChanges) = ValueRuleEngine.Apply(valueRules, enriched);
            var normalizedJson = Json.Write(r);
            var identityHash = Hash(IdentityPart(r));
            var contentHash = Hash(ContentPart(r));
            var facts = RecordFacts.From(r, settings);

            if (!existing.TryGetValue(r.RecordId, out var e))
            {
                e = new SourceRecordEntity
                {
                    Id = Guid.CreateVersion7(), IntegrationId = integrationId, Source = r.Source.ToString(), RecordId = r.RecordId,
                    FirstSeenAt = now, NeedsMatch = true,
                };
                db.SourceRecords.Add(e);
                existing[r.RecordId] = e;
                created++;
            }
            else
            {
                var oldIdentity = e.ContentHash.Split('|').FirstOrDefault();
                var oldContent = e.ContentHash.Split('|').Skip(1).FirstOrDefault();
                if (oldIdentity != identityHash)
                {
                    var prev = Json.TryRead<SourceRecord>(e.NormalizedJson);
                    e.NeedsMatch = true;
                    // Never cleared here: a revalidation asked for earlier (an earlier batch, "ignore this serial
                    // number") stands until matching has done it.
                    e.NeedsRevalidation |= e.DeviceId is not null && IdentityChecks.NeedsRevalidation(prev, r, settings);
                }
                if (oldContent != contentHash || oldIdentity != identityHash)
                {
                    changed++;
                    if (e.DeviceId is { } d) dirtyDevices.Add(d);
                }
                if (e.IsDeleted)
                {
                    e.IsDeleted = false;
                    e.NeedsMatch = true;
                    if (e.DeviceId is { } d) dirtyDevices.Add(d);
                }
            }

            e.ContentHash = $"{identityHash}|{contentHash}";
            e.NormalizedJson = normalizedJson;
            e.RawFieldsJson = ruleChanges.Count == 0 ? null : Json.Write(enriched.Fields);
            e.Hostname = facts.Hostname;
            e.Serial = facts.Serial;
            e.Manufacturer = facts.Manufacturer;
            e.SmbiosUuid = UuidNormalizer.Normalize(r.Ids.SmbiosUuid);
            // Keep the last known date when a source stops reporting one (vCenter reports none for a powered-off VM):
            // "last seen" must not fall back to unknown, or the device would look as if no source knew it.
            e.LastSeenAt = r.LastSeen ?? e.LastSeenAt;
            e.LastReceivedAt = now;
            e.IsDisabled = r.Disabled is not null && !r.Disabled.Reason.Contains("hidden", StringComparison.OrdinalIgnoreCase);
            e.IsHidden = r.Disabled?.Reason.Contains("hidden", StringComparison.OrdinalIgnoreCase) == true;
            e.MissingRuns = 0;
            e.Ownership = r.Ownership.ToString();

            // Identity history for clone detection (spec 5.6)
            var history = Json.TryRead<List<IdentityObservation>>(e.IdentityHistoryJson) ?? [];
            var last = history.LastOrDefault();
            if (last is null || last.Hostname != r.Ids.Hostname || last.Serial != r.Ids.Serial || last.SmbiosUuid != r.Ids.SmbiosUuid)
                history.Add(new IdentityObservation(now, r.Ids.Hostname, r.Ids.Serial, r.Ids.SmbiosUuid));
            history = history.Where(h => now - h.At <= TimeSpan.FromDays(30)).TakeLast(20).ToList();
            e.IdentityHistoryJson = Json.Write(history);
            var unstable = IdentityChecks.IsUnstable(history, now);
            if (unstable != e.IdentityUnstable)
            {
                e.IdentityUnstable = unstable;
                e.NeedsMatch = true;
                if (e.DeviceId is { } d) dirtyDevices.Add(d);
            }
        }
    }

    internal static string Hashes(SourceRecord r) => $"{Hash(IdentityPart(r))}|{Hash(ContentPart(r))}";

    private static string IdentityPart(SourceRecord r) => Json.Write(new
    {
        r.Ids, Macs = r.Adapters.Select(a => (a.Mac, a.Type, a.Bus)).Select(x => $"{x.Mac}/{x.Type}/{x.Bus}").OrderBy(x => x), r.Ownership, r.ParentRecordId,
        Model = r.Field(FieldKeys.Model), Os = r.Field(FieldKeys.OsName),
    });

    private static string ContentPart(SourceRecord r) => Json.Write(new
    {
        Fields = r.Fields.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Value}"),
        Sw = r.Software?.Items.OrderBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Version, StringComparer.Ordinal)
            .ThenBy(i => i.Publisher, StringComparer.Ordinal).ThenBy(i => i.Scope).ThenBy(i => i.Architecture, StringComparer.Ordinal)
            .ThenBy(i => i.UpgradeCode, StringComparer.Ordinal).ThenBy(i => i.PackageFamilyName, StringComparer.Ordinal),
        Complete = r.Software?.IsComplete,
        AllProfiles = r.Software?.AllUserProfilesEnumerated,
        Disabled = r.Disabled?.Reason,
        SeenDay = r.LastSeen?.UtcDateTime.Date,
    });

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
}
