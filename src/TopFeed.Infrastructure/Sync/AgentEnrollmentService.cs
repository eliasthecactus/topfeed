using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Matching;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Where a pending agent's inventory would be written.</summary>
/// <param name="Kind">existing (TOPdesk asset found), new (not in TOPdesk), review (candidate or conflict).</param>
public sealed record AgentPreview(string Kind, Guid? DeviceId, string? DeviceName, string? Method, string Text);

public sealed record EnrollRequest(Guid AgentId, string Secret, string? Hostname, string? SerialNumber, string? SmbiosUuid,
    string? Manufacturer, string? Model, string? OsName, string? AgentVersion);

public sealed record EnrollResult(string Status, string Message);

public enum AgentAuthStatus { Unknown, Pending, Approved, Rejected, Revoked }

public sealed record AgentAuthResult(AgentAuthStatus Status, AgentEnrollmentEntity? Enrollment);

/// <summary>
/// Per-device credentials for push agents (spec 8.1). An agent without an enrollment key registers with a secret it generated
/// itself and waits for an admin; an agent with a valid enrollment key is approved at once. Afterwards the agent authenticates
/// with its agent ID and secret. Only SHA-256 hashes of secrets are stored.
/// </summary>
public sealed class AgentEnrollmentService(IDbContextFactory<TopFeedDbContext> dbFactory, SettingsStore settings)
{
    public const int MaxPendingTotal = 2000;
    public const int MaxPendingPerIp = 50;
    private const string AuditArea = "agent";

    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <param name="approvedVia">Name of a valid enrollment key, or null for manual approval.</param>
    public async Task<EnrollResult> EnrollAsync(EnrollRequest req, string? approvedVia, string? remoteIp, CancellationToken ct = default)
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
            Id = Guid.CreateVersion7(), AgentId = agentId, SecretHash = hash, RequestedAt = now, LastContactAt = now, RemoteIp = remoteIp,
            Hostname = Clip(req.Hostname, 255), Serial = Clip(req.SerialNumber, 100), SmbiosUuid = Clip(req.SmbiosUuid, 64),
            Manufacturer = Clip(req.Manufacturer, 100), Model = Clip(req.Model, 200), OsName = Clip(req.OsName, 200), AgentVersion = Clip(req.AgentVersion, 40),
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
        else if (await SameMachine(db, e).AnyAsync(ct))
        {
            e.Warning = "Another approved agent already reports this serial number and UUID. Expected after a wipe or reinstall of the device "
                        + "(approving replaces the old agent); otherwise another machine may be impersonating it.";
        }
        if (e.Status == "approved")
            foreach (var old in await SameMachine(db, e).ToListAsync(ct)) { old.Status = "revoked"; old.DecidedAt = now; old.DecisionNote = "replaced: the device was set up again"; }
        db.AgentEnrollments.Add(e);
        await db.SaveChangesAsync(ct);
        return new(e.Status, Describe(e.Status));
    }

    public async Task<AgentAuthResult> AuthenticateAsync(string? agentId, string? secret, CancellationToken ct = default)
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
        if (match.LastContactAt is null || DateTimeOffset.UtcNow - match.LastContactAt > TimeSpan.FromMinutes(5))
            await db.AgentEnrollments.Where(e => e.Id == match.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.LastContactAt, DateTimeOffset.UtcNow), ct);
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
    /// <returns>True when the inventory may be processed.</returns>
    public async Task<bool> VerifyIdentityAsync(Guid enrollmentId, PushPayload payload, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == enrollmentId, ct);
        if (e is null || e.Status != "approved") return false;

        var serial = Clip(payload.SerialNumber, 100);
        var uuid = Clip(payload.SmbiosUuid, 64);
        var changes = new List<string>();
        if (Differs(e.Serial, serial)) changes.Add($"serial number {e.Serial} → {serial ?? "(none)"}");
        if (Differs(e.SmbiosUuid, uuid)) changes.Add($"SMBIOS UUID {e.SmbiosUuid} → {uuid ?? "(none)"}");
        if (changes.Count == 0)
        {
            if (e.Serial is null && serial is not null || e.SmbiosUuid is null && uuid is not null)
            {
                e.Serial ??= serial;
                e.SmbiosUuid ??= uuid;
                await db.SaveChangesAsync(ct);
            }
            return true;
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
        return false;

        // A pinned value must stay the same; "not pinned yet" accepts anything.
        static bool Differs(string? pinned, string? reported) =>
            pinned is not null && !string.Equals(pinned.Trim(), reported?.Trim(), StringComparison.OrdinalIgnoreCase);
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
        foreach (var old in await SameMachine(db, e).ToListAsync(ct))
        {
            old.Status = "revoked";
            old.DecidedAt = now;
            old.DecisionNote = "replaced: the device was set up again";
        }
        e.Status = "approved";
        e.ApprovedVia = "manual";
        e.DecidedAt = now;
        e.DecidedBy = user;
        e.DecisionNote = note;
        e.CreateAssetOnApproval = createAsset;
        if (e.PendingPayloadJson is { } json)
        {
            var p = Json.Read<PushPayload>(json);
            db.IngestQueue.Add(new IngestQueueEntity { Id = Guid.CreateVersion7(), AgentId = e.AgentId, CollectedAt = p.CollectedAt, ReceivedAt = now, PayloadJson = json });
            e.PendingPayloadJson = null;
        }
        Audit(db, user, e.AgentId, "pending", $"approved ({e.Hostname}){(createAsset ? ", create TOPdesk asset" : "")}{(note is null ? "" : $": {note}")}", now);
        await db.SaveChangesAsync(ct);
        return new(true, createAsset
            ? "Approved. The inventory is processed in the next sync run and the TOPdesk asset is created there (respecting dry run)."
            : "Approved. The inventory is processed in the next sync run.");
    }

    /// <summary>Approved agents with another agent ID that report the same serial number and SMBIOS UUID (both must be known).</summary>
    private static IQueryable<AgentEnrollmentEntity> SameMachine(TopFeedDbContext db, AgentEnrollmentEntity e) =>
        e.Serial is null || e.SmbiosUuid is null
            ? db.AgentEnrollments.Where(x => false)
            : db.AgentEnrollments.Where(x => x.Status == "approved" && x.AgentId != e.AgentId
                && x.Serial != null && x.SmbiosUuid != null
                && x.Serial.ToLower() == e.Serial.ToLower() && x.SmbiosUuid.ToLower() == e.SmbiosUuid.ToLower());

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
        Audit(db, user, e.AgentId, from, $"{to} ({e.Hostname}){(note is null ? "" : $": {note}")}", now);
        await db.SaveChangesAsync(ct);
        return new(true, to == "rejected" ? "Rejected. The device's inventory is not accepted." : "Revoked. The agent has to enrol again.");
    }

    /// <summary>Pending requests older than <paramref name="maxAge"/> are removed (the agent enrols again on its next run).</summary>
    public async Task<int> ExpireAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cutoff = DateTimeOffset.UtcNow - maxAge;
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
        var index = await new MatchingService(matchSettings, rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), mapping).BuildIndexAsync(db, now, ct);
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

    private static string? Clip(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim().Length > max ? v.Trim()[..max] : v.Trim();

    private static void Audit(TopFeedDbContext db, string user, string key, string? oldValue, string? newValue, DateTimeOffset at) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = at, User = user, Area = AuditArea, Key = key, OldValue = oldValue, NewValue = newValue });
}
