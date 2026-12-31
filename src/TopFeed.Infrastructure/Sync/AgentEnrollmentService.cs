using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Matching;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Where a pending agent's inventory would be written.</summary>
/// <param name="Kind">existing (TOPdesk asset found), new (not in TOPdesk), review (candidate or conflict).</param>
public sealed record AgentPreview(string Kind, Guid? DeviceId, string? DeviceName, string? Method, string Text);

/// <param name="Reason">Why the agent registers, in its own words (agent 1.6.1 and later): no saved credential, one it
/// cannot read, or one TopFeed did not accept. Shown to the admin; it is only the agent's claim.</param>
public sealed record EnrollRequest(Guid AgentId, string Secret, string? Hostname, string? SerialNumber, string? SmbiosUuid,
    string? Manufacturer, string? Model, string? OsName, string? AgentVersion, string? Reason = null);

public sealed record EnrollResult(string Status, string Message);

public enum AgentAuthStatus { Unknown, Pending, Approved, Rejected, Revoked }

public sealed record AgentAuthResult(AgentAuthStatus Status, AgentEnrollmentEntity? Enrollment);

/// <summary>Result of comparing an approved agent's inventory with the machine it was approved for.</summary>
public enum AgentIdentityCheck
{
    /// <summary>Same machine (or nothing pinned yet): process the inventory.</summary>
    Ok,
    /// <summary>Another serial number or UUID: the agent is back in "pending".</summary>
    Changed,
    /// <summary>Serial number and UUID missing (e.g. a run without root): not processed, the approval stays.</summary>
    Incomplete,
}

/// <summary>
/// Per-device credentials for push agents (spec 8.1). An agent without an enrollment key registers with a secret it generated
/// itself and waits for an admin; an agent with a valid enrollment key is approved at once. Afterwards the agent authenticates
/// with its agent ID and secret. Only SHA-256 hashes of secrets are stored.
/// </summary>
public sealed partial class AgentEnrollmentService(IDbContextFactory<TopFeedDbContext> dbFactory, SettingsStore settings)
{
    public const int MaxPendingTotal = 2000;
    public const int MaxPendingPerIp = 50;
    private const string AuditArea = "agent";

    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <param name="approvedVia">Name of a valid enrollment key, or null for manual approval.</param>
    /// <param name="proxyId">The integration proxy that passed the request on.</param>
    public async Task<EnrollResult> EnrollAsync(EnrollRequest req, string? approvedVia, string? remoteIp, Guid? proxyId = null, CancellationToken ct = default)
    {
        if (req.AgentId == Guid.Empty) return new("invalid", "agent_id is required.");
        if (string.IsNullOrEmpty(req.Secret) || req.Secret.Length is < 32 or > 200) return new("invalid", "secret must be 32 to 200 characters.");
        var agentId = req.AgentId.ToString();
        var hash = Hash(req.Secret);
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var same = await db.AgentEnrollments.FirstOrDefaultAsync(e => e.AgentId == agentId && e.SecretHash == hash, ct);
        if (same is not null)
        {
            // Repeated enrolment with the same secret (agent restarted before it saved the answer): idempotent.
            same.LastContactAt = now;
            same.ProxyId = proxyId;
            await db.SaveChangesAsync(ct);
            return new(same.Status, Describe(same.Status));
        }

        if (approvedVia is null)
        {
            var pending = await db.AgentEnrollments.CountAsync(e => e.Status == "pending", ct);
            if (pending >= MaxPendingTotal) return new("throttled", "Too many devices are waiting for approval. Try again later.");
            if (remoteIp is not null && await db.AgentEnrollments.CountAsync(e => e.Status == "pending" && e.RemoteIp == remoteIp, ct) >= MaxPendingPerIp)
                return new("throttled", "Too many pending requests from this address. Try again later.");
        }

        var e = new AgentEnrollmentEntity
        {
            Id = Guid.CreateVersion7(), AgentId = agentId, SecretHash = hash, RequestedAt = now, LastContactAt = now, RemoteIp = remoteIp, ProxyId = proxyId,
            Hostname = Clip(req.Hostname, 255), Serial = Clip(req.SerialNumber, 100), SmbiosUuid = Clip(req.SmbiosUuid, 64),
            Manufacturer = Clip(req.Manufacturer, 100), Model = Clip(req.Model, 200), OsName = Clip(req.OsName, 200), AgentVersion = Clip(req.AgentVersion, 40),
            RegisterReason = Clip(req.Reason, 1000),
        };
        var active = await db.AgentEnrollments.Where(x => x.AgentId == agentId && x.Status == "approved").ToListAsync(ct);
        if (approvedVia is not null)
        {
            e.Status = "approved";
            e.ApprovedVia = approvedVia;
            e.DecidedAt = now;
            e.DecidedBy = approvedVia;
            // The new credential replaces older ones of the same agent (reinstall).
            foreach (var old in active) { old.Status = "revoked"; old.DecidedAt = now; old.DecisionNote = "replaced by a new enrolment"; }
            Audit(db, approvedVia, agentId, null, $"approved automatically ({e.Hostname})", now);
        }
        else if (active.Count > 0)
        {
            e.Warning = "This agent ID is already enrolled with another secret. Expected after a reinstall; otherwise another machine may be impersonating it.";
        }
        else if ((await SameMachineAsync(db, e, ct)).Count > 0)
        {
            e.Warning = "Another approved agent already reports this serial number and UUID. Expected after a wipe or reinstall of the device "
                        + "(approving replaces the old agent); otherwise another machine may be impersonating it.";
        }
        if (e.Status == "approved")
            foreach (var old in await SameMachineAsync(db, e, ct)) { old.Status = "revoked"; old.DecidedAt = now; old.DecisionNote = "replaced: the device was set up again"; }
        // One waiting request per device: an agent that registers again (reinstall, lost credential) replaces its
        // older requests, so the admin decides once. An enrolment without a key proves nothing, though: the agent ID,
        // serial number and UUID in it are only claims, and whoever knows them could otherwise remove the request (and
        // the held inventory) of the real device. Such an enrolment therefore replaces only requests from its own
        // address. A request from elsewhere stays and both wait, flagged, for the admin (whose decision on one
        // settles the others).
        var others = await OtherRequestsAsync(db, e, ct);
        var replaced = approvedVia is not null ? others : others.Where(o => remoteIp is not null && o.RemoteIp == remoteIp).ToList();
        if (approvedVia is null && replaced.Count < others.Count)
        {
            const string duplicate = "Another waiting request from a different address claims the same device (same agent ID, or same serial number and UUID). "
                + "Expected after a reinstall from another network; otherwise one of them may be impersonating the device. Check both before approving one.";
            e.Warning ??= duplicate;
            foreach (var o in others.Except(replaced)) o.Warning ??= duplicate;
        }
        else if (approvedVia is null && replaced.Count > 0)
            e.Warning ??= "This request replaced an earlier waiting request for the same device. Expected after a reinstall; otherwise another machine may be impersonating it.";
        CloseOtherRequests(db, e, replaced, "revoked", ReplacedNote, now);
        db.AgentEnrollments.Add(e);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            var raced = await db.AgentEnrollments.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == agentId && x.SecretHash == hash, ct);
            if (raced is not null) return new(raced.Status, Describe(raced.Status));
            throw;
        }
        return new(e.Status, Describe(e.Status));
    }

    /// <param name="proxyId">The integration proxy that passed the request on.</param>
    public async Task<AgentAuthResult> AuthenticateAsync(string? agentId, string? secret, Guid? proxyId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(agentId) || string.IsNullOrEmpty(secret) || !Guid.TryParse(agentId, out var g)) return new(AgentAuthStatus.Unknown, null);
        var id = g.ToString();
        var hash = Encoding.ASCII.GetBytes(Hash(secret));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidates = await db.AgentEnrollments.AsNoTracking().Where(e => e.AgentId == id).ToListAsync(ct);
        var match = candidates.FirstOrDefault(e => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(e.SecretHash), hash));
        if (match is null) return new(AgentAuthStatus.Unknown, null);
        var status = match.Status switch
        {
            "approved" => AgentAuthStatus.Approved,
            "pending" => AgentAuthStatus.Pending,
            "rejected" => AgentAuthStatus.Rejected,
            _ => AgentAuthStatus.Revoked,
        };
        if (match.LastContactAt is null || match.ProxyId != proxyId || DateTimeOffset.UtcNow - match.LastContactAt > TimeSpan.FromMinutes(5))
            await db.AgentEnrollments.Where(e => e.Id == match.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.LastContactAt, DateTimeOffset.UtcNow).SetProperty(e => e.ProxyId, proxyId), ct);
        return new(status, match);
    }

    /// <summary>Keeps the latest inventory of a pending agent and works out where it would be written.</summary>
    public async Task HoldPayloadAsync(Guid enrollmentId, PushPayload payload, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == enrollmentId, ct);
        if (e is null || e.Status != "pending") return;
        await HoldAsync(db, e, payload, now, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// An approval is valid for one machine: the serial number and SMBIOS UUID the agent had when it was approved.
    /// A later inventory with a different serial or UUID is not processed; the agent goes back to "pending" and an
    /// administrator decides again. Without this, an approved agent (or a copied secret) could write into any asset
    /// by reporting its serial. Values the agent had not reported before approval are pinned on first use.
    /// </summary>
    /// <remarks>
    /// Values are compared after normalization, so placeholders such as "To be filled by O.E.M." or an all-F UUID
    /// count as "not reported". A missing value is not a change (a run without root cannot read the serial on
    /// Linux), but an inventory that confirms none of the pinned values is not processed either.
    /// </remarks>
    public async Task<AgentIdentityCheck> VerifyIdentityAsync(Guid enrollmentId, PushPayload payload, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == enrollmentId, ct);
        if (e is null || e.Status != "approved") return AgentIdentityCheck.Changed;

        var serial = Clip(payload.SerialNumber, 100);
        var uuid = Clip(payload.SmbiosUuid, 64);
        string? pinnedSerial = SerialNormalizer.Normalize(e.Serial), reportedSerial = SerialNormalizer.Normalize(serial);
        string? pinnedUuid = UuidNormalizer.Normalize(e.SmbiosUuid), reportedUuid = UuidNormalizer.Normalize(uuid);
        var changes = new List<string>();
        if (pinnedSerial is not null && reportedSerial is not null && pinnedSerial != reportedSerial)
            changes.Add($"serial number {e.Serial} → {serial}");
        if (pinnedUuid is not null && reportedUuid is not null && pinnedUuid != reportedUuid)
            changes.Add($"SMBIOS UUID {e.SmbiosUuid} → {uuid}");
        if (changes.Count == 0)
        {
            var anyPinned = pinnedSerial is not null || pinnedUuid is not null;
            var confirmed = pinnedSerial is not null && pinnedSerial == reportedSerial || pinnedUuid is not null && pinnedUuid == reportedUuid;
            if (anyPinned && !confirmed) return AgentIdentityCheck.Incomplete;
            // Pin real values the agent had not reported before (a placeholder counts as not reported).
            if (pinnedSerial is null && reportedSerial is not null || pinnedUuid is null && reportedUuid is not null)
            {
                if (pinnedSerial is null && reportedSerial is not null) e.Serial = serial;
                if (pinnedUuid is null && reportedUuid is not null) e.SmbiosUuid = uuid;
                await db.SaveChangesAsync(ct);
            }
            return AgentIdentityCheck.Ok;
        }

        var approvedAs = e.Hostname;
        e.Status = "pending";
        e.RequestedAt = now; // counts as a new request: the admins are notified again
        e.DecidedAt = null;
        e.DecidedBy = null;
        e.ApprovedVia = null;
        e.CreateAssetOnApproval = false;
        e.Warning = $"Approved as {approvedAs}, but now reports a different machine: {string.Join(", ", changes)}. "
                    + "Expected after a mainboard replacement; otherwise the agent secret may have been copied to another machine.";
        await HoldAsync(db, e, payload, now, ct);
        Audit(db, "system", e.AgentId, "approved", $"back to pending, identity changed ({string.Join(", ", changes)})", now);
        await db.SaveChangesAsync(ct);
        return AgentIdentityCheck.Changed;
    }

    private async Task HoldAsync(TopFeedDbContext db, AgentEnrollmentEntity e, PushPayload payload, DateTimeOffset now, CancellationToken ct)
    {
        e.PendingPayloadJson = Json.Write(payload);
        e.Hostname = Clip(payload.Hostname, 255) ?? e.Hostname;
        e.Serial = Clip(payload.SerialNumber, 100) ?? e.Serial;
        e.SmbiosUuid = Clip(payload.SmbiosUuid, 64) ?? e.SmbiosUuid;
        e.Manufacturer = Clip(payload.Manufacturer, 100) ?? e.Manufacturer;
        e.Model = Clip(payload.Model, 200) ?? e.Model;
        e.OsName = Clip(payload.Os?.Name, 200) ?? e.OsName;
        e.LastContactAt = now;
        e.PreviewJson = Json.Write(await PreviewAsync(db, payload, now, ct));
    }

    /// <summary>Approves a pending agent; its held inventory is queued and processed in the next sync run.</summary>
    public async Task<ResolutionResult> ApproveAsync(Guid id, string user, bool createAsset, string? note = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null) return new(false, "Request not found.");
        if (e.Status != "pending") return new(false, $"The request is already {e.Status}.");
        foreach (var old in await db.AgentEnrollments.Where(x => x.AgentId == e.AgentId && x.Status == "approved" && x.Id != e.Id).ToListAsync(ct))
        {
            old.Status = "revoked";
            old.DecidedAt = now;
            old.DecisionNote = "replaced by a newer approved enrolment";
        }
        // The device was wiped and set up again: its previous agent (other agent ID, same machine) is replaced.
        foreach (var old in await SameMachineAsync(db, e, ct))
        {
            old.Status = "revoked";
            old.DecidedAt = now;
            old.DecisionNote = "replaced: the device was set up again";
        }
        CloseOtherRequests(db, e, await OtherRequestsAsync(db, e, ct), "revoked", "replaced: another request from the same device was approved", now);
        e.Status = "approved";
        e.ApprovedVia = "manual";
        e.DecidedAt = now;
        e.DecidedBy = user;
        e.DecisionNote = note;
        e.CreateAssetOnApproval = createAsset;
        if (e.PendingPayloadJson is { } json)
        {
            var p = Json.Read<PushPayload>(json);
            // The same inventory may already be queued (unique per agent and collection time).
            if (!await db.IngestQueue.AnyAsync(q => q.AgentId == e.AgentId && q.CollectedAt == p.CollectedAt, ct))
                db.IngestQueue.Add(new IngestQueueEntity { Id = Guid.CreateVersion7(), AgentId = e.AgentId, CollectedAt = p.CollectedAt, ReceivedAt = now, PayloadJson = json });
            e.PendingPayloadJson = null;
        }
        // The held inventory may be hours old: the agent sends a fresh one at its next check-in, so the device shows
        // current data soon after the approval instead of at the next regular report.
        e.ReportRequestedAt = now;
        e.ReportRequestedBy = user;
        Audit(db, user, e.AgentId, "pending", $"approved ({e.Hostname}){(createAsset ? ", create TOPdesk asset" : "")}{(note is null ? "" : $": {note}")}", now);
        await db.SaveChangesAsync(ct);
        return new(true, createAsset
            ? "Approved. The inventory is processed in the next sync run and the TOPdesk asset is created there (respecting dry run). The agent sends a fresh one at its next check-in."
            : "Approved. The inventory is processed in the next sync run. The agent sends a fresh one at its next check-in.");
    }

    /// <summary>
    /// Approved agents with another agent ID that report the same serial number and SMBIOS UUID. Both must be real
    /// values: placeholders ("To be filled by O.E.M.", an all-F UUID) are shared by unrelated machines.
    /// </summary>
    private static async Task<List<AgentEnrollmentEntity>> SameMachineAsync(TopFeedDbContext db, AgentEnrollmentEntity e, CancellationToken ct)
    {
        var serial = SerialNormalizer.Normalize(e.Serial);
        var uuid = UuidNormalizer.Normalize(e.SmbiosUuid);
        if (serial is null || uuid is null) return [];
        var ids = await SameUuidAsync(db, "approved", uuid, ct);
        if (ids.Count == 0) return [];
        var candidates = await db.AgentEnrollments.Where(x => ids.Contains(x.Id) && x.Status == "approved" && x.AgentId != e.AgentId).ToListAsync(ct);
        return candidates.Where(x => SerialNormalizer.Normalize(x.Serial) == serial && UuidNormalizer.Normalize(x.SmbiosUuid) == uuid).ToList();
    }

    /// <summary>
    /// Other waiting requests of the same device: the same agent ID, or the same real serial number and SMBIOS UUID.
    /// </summary>
    private static async Task<List<AgentEnrollmentEntity>> OtherRequestsAsync(TopFeedDbContext db, AgentEnrollmentEntity e, CancellationToken ct)
    {
        var serial = SerialNormalizer.Normalize(e.Serial);
        var uuid = UuidNormalizer.Normalize(e.SmbiosUuid);
        var ids = serial is not null && uuid is not null ? await SameUuidAsync(db, "pending", uuid, ct) : [];
        var candidates = await db.AgentEnrollments
            .Where(x => x.Status == "pending" && x.Id != e.Id && (x.AgentId == e.AgentId || ids.Contains(x.Id))).ToListAsync(ct);
        return candidates.Where(x => x.AgentId == e.AgentId
            || SerialNormalizer.Normalize(x.Serial) == serial && UuidNormalizer.Normalize(x.SmbiosUuid) == uuid).ToList();
    }

    /// <summary>
    /// IDs of the enrolments in a status whose SMBIOS UUID is the given one, compared in the database as
    /// <see cref="UuidNormalizer.Normalize"/> does (hex digits only, any case). Enrolment is open to anyone, so the
    /// table is never loaded to compare in memory; the callers check the few rows found with the real normalizers.
    /// </summary>
    private static async Task<List<Guid>> SameUuidAsync(TopFeedDbContext db, string status, string normalizedUuid, CancellationToken ct)
    {
        var hex = normalizedUuid.Replace("-", "", StringComparison.Ordinal);
        return await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM agent_enrollments
            WHERE status = {status} AND serial IS NOT NULL AND smbios_uuid IS NOT NULL
              AND lower(regexp_replace(smbios_uuid, '[^0-9A-Fa-f]', '', 'g')) = {hex}
            ORDER BY requested_at DESC, id
            LIMIT {SameDeviceLimit}
            """).ToListAsync(ct);
    }

    /// <summary>Most enrolments of one machine looked at; real machines have one or two.</summary>
    private const int SameDeviceLimit = 200;
    private const string ReplacedNote = "replaced by a newer request from the same device";

    private static void CloseOtherRequests(TopFeedDbContext db, AgentEnrollmentEntity e, List<AgentEnrollmentEntity> others, string status, string note, DateTimeOffset now)
    {
        if (others.Count == 0) return;
        foreach (var old in others)
        {
            old.Status = status;
            old.DecidedAt = now;
            old.DecidedBy = "system";
            old.DecisionNote = note;
            old.PendingPayloadJson = null;
        }
        Audit(db, "system", e.AgentId, "pending", $"{others.Count} older request{(others.Count == 1 ? "" : "s")} of {e.Hostname} {status}: {note}", now);
    }

    public Task<ResolutionResult> RejectAsync(Guid id, string user, string? note = null, CancellationToken ct = default) =>
        DecideAsync(id, user, "pending", "rejected", note, ct);

    /// <summary>Withdraws an approved credential. The agent has to enrol again (and be approved again).</summary>
    public Task<ResolutionResult> RevokeAsync(Guid id, string user, string? note = null, CancellationToken ct = default) =>
        DecideAsync(id, user, "approved", "revoked", note, ct);

    private async Task<ResolutionResult> DecideAsync(Guid id, string user, string from, string to, string? note, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null) return new(false, "Request not found.");
        if (e.Status != from) return new(false, $"The request is {e.Status}, not {from}.");
        e.Status = to;
        e.DecidedAt = now;
        e.DecidedBy = user;
        e.DecisionNote = note;
        e.PendingPayloadJson = null;
        // The decision is about the device: its other waiting requests are rejected with it.
        if (to == "rejected")
            CloseOtherRequests(db, e, await OtherRequestsAsync(db, e, ct), "rejected", "rejected together with another request from the same device", now);
        Audit(db, user, e.AgentId, from, $"{to} ({e.Hostname}){(note is null ? "" : $": {note}")}", now);
        await db.SaveChangesAsync(ct);
        return new(true, to == "rejected" ? "Rejected. The device's inventory is not accepted." : "Revoked. The agent has to enrol again.");
    }

    /// <summary>
    /// Pending requests older than <paramref name="maxAge"/> are removed (the agent enrols again on its next run), and
    /// with them the waiting requests a newer request replaced that long ago. Those were never approved and anyone can
    /// produce them, so they must not pile up; an agent still using such a secret is told to enrol again either way.
    /// Returns the number of pending requests removed.
    /// </summary>
    public async Task<int> ExpireAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cutoff = DateTimeOffset.UtcNow - maxAge;
        await db.AgentEnrollments.Where(e => e.Status == "revoked" && e.DecidedBy == "system" && e.ApprovedVia == null
            && e.DecisionNote == ReplacedNote && e.DecidedAt < cutoff).ExecuteDeleteAsync(ct);
        return await db.AgentEnrollments.Where(e => e.Status == "pending" && (e.LastContactAt ?? e.RequestedAt) < cutoff).ExecuteDeleteAsync(ct);
    }

    private async Task<AgentPreview> PreviewAsync(TopFeedDbContext db, PushPayload payload, DateTimeOffset now, CancellationToken ct)
    {
        var rules = await settings.RulesAsync(ct);
        var mapping = await settings.MappingAsync(ct);
        var matchSettings = rules.ToMatchSettings();
        var record = PushIngest.ToRecord(payload, now);
        var existing = await db.SourceRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.IntegrationId == PushIngest.IntegrationId && r.RecordId == record.RecordId, ct);
        var index = await new MatchingService(matchSettings, rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), mapping)
            .BuildPreviewIndexAsync(db, record, now, ct, existing?.DeviceId);
        var result = new DeviceMatcher(matchSettings).Match(record, index, new MatchContext { Now = now, CurrentDeviceId = existing?.DeviceId });
        string? Name(Guid? id) => id is null ? null : db.Devices.AsNoTracking().Where(d => d.Id == id).Select(d => d.TopdeskName).FirstOrDefault();

        return result.Outcome switch
        {
            MatchOutcome.Linked or MatchOutcome.WeakLinked when result.DeviceId is { } d =>
                new("existing", d, Name(d), result.Method.ToString(), $"Updates TOPdesk asset {Name(d)} (matched by {MethodText(result.Method)})"),
            MatchOutcome.Candidate when result.Candidates.Count > 0 =>
                new("review", result.Candidates[0].DeviceId, Name(result.Candidates[0].DeviceId), "Hostname",
                    $"Possibly TOPdesk asset {Name(result.Candidates[0].DeviceId)} (hostname only); needs a decision under Matching"),
            MatchOutcome.Conflict =>
                new("review", null, null, null, $"Conflict: {result.Reason}"),
            _ => new("new", null, null, null, "Not in TOPdesk yet: appears as unknown device (or create the asset on approval)"),
        };
    }

    private static string MethodText(MatchMethod m) => m switch
    {
        MatchMethod.Serial => "serial number",
        MatchMethod.Mac => "MAC address",
        MatchMethod.IdentityAnchor => "device ID",
        MatchMethod.Existing or MatchMethod.Manual => "existing link",
        MatchMethod.HostnameScored => "hostname and other attributes",
        MatchMethod.HostnameWeak => "hostname",
        _ => "matching",
    };

    private static string Describe(string status) => status switch
    {
        "approved" => "Approved. Send the inventory with the agent ID and secret.",
        "pending" => "Registered. An administrator has to approve this device.",
        "rejected" => "This device was rejected by an administrator.",
        _ => "This credential is no longer valid. Enrol again.",
    };

    /// <summary>A text as it is stored: trimmed, cut to the column, without NUL characters (PostgreSQL refuses them); null when nothing is left.</summary>
    private static string? Clip(string? v, int max)
    {
        var text = v?.Replace("\0", "", StringComparison.Ordinal).Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] : text;
    }

    private static void Audit(TopFeedDbContext db, string user, string key, string? oldValue, string? newValue, DateTimeOffset at) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = at, User = user, Area = AuditArea, Key = key, OldValue = oldValue, NewValue = newValue });
}
