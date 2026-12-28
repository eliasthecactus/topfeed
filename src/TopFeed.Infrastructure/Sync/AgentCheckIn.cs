using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>What an agent sends when it asks whether a report is due (agent 1.3 and later).</summary>
/// <param name="Server">The address the agent used, so the admin sees which devices come through a reverse proxy.</param>
/// <param name="Nonce">Random value the signed answer repeats, so an old answer cannot be replayed (agent 1.4+).</param>
/// <param name="KeyId">TopFeed signing key the agent trusts; empty when it has none (agent 1.4+).</param>
/// <param name="UpdateMode">"signed", "tls" or "none": how the agent can replace itself (agent 1.4+).</param>
/// <param name="Platform">"windows", "linux" or "macos" (agent 1.5+).</param>
/// <param name="AllowUpdate">The device allows updates started by TopFeed (agent 1.5+).</param>
/// <param name="AllowExtensions">The device runs extensions from TopFeed (agent 1.5+).</param>
/// <param name="CollectAccess">The device allows collecting accounts and access (agent 1.8+).</param>
public sealed record CheckInRequest(string? AgentVersion, string? Server, string? Nonce = null, string? KeyId = null, string? UpdateMode = null,
    string? Platform = null, bool? AllowUpdate = null, bool? AllowExtensions = null, bool? CollectAccess = null)
{
    public static readonly string[] UpdateModes = ["signed", "tls", "none"];

    /// <summary>The nonce when it has the expected form (16 to 64 letters and digits), otherwise null.</summary>
    public string? SafeNonce => Nonce is { Length: >= 16 and <= 64 } n && n.All(char.IsAsciiLetterOrDigit) ? n : null;

    public string? SafeKeyId => KeyId is { Length: 16 } k && k.All(char.IsAsciiHexDigitLower) ? k : null;
}

/// <summary>The server's answer to a check-in.</summary>
/// <param name="Report">Collect and send the full inventory now.</param>
/// <param name="Reason">Why (or why not), for the agent's log.</param>
/// <param name="CheckMinutes">Skip scheduled runs until this many minutes have passed.</param>
/// <param name="Update">Replace the script with the one on the server, then report.</param>
/// <param name="LatestVersion">Version of the script the server hands out.</param>
/// <param name="Servers">Other addresses the agent may try when its own does not answer.</param>
/// <param name="Extensions">"name:sha256;..." for an approved agent that allows extensions, otherwise null.</param>
/// <param name="Access">TopFeed takes accounts and access (<see cref="AgentConfig.CollectAccess"/>).</param>
public sealed record CheckInAnswer(bool Report, string Reason, int CheckMinutes, bool Update, string LatestVersion, IReadOnlyList<string> Servers,
    string? Extensions = null, bool Access = false);

/// <summary>
/// Decides when an agent sends its full inventory. The agent asks often and cheaply; the server keeps the rhythm. Between
/// two reports, an agent from 1.9 sends one on its own when the installed software changed.
/// </summary>
public static class AgentSchedule
{
    public static readonly TimeSpan FastDuration = TimeSpan.FromHours(2);

    public static (bool Report, string Reason) Decide(AgentEnrollmentEntity e, AgentConfig cfg, DateTimeOffset now)
    {
        if (e.LastReportAt is null) return (true, "no report received yet");
        if (e.ReportRequestedAt is not null) return (true, $"requested by {e.ReportRequestedBy ?? "an administrator"}");
        if (e.FastUntil > now) return (true, $"reports on every check-in until {e.FastUntil.Value.ToUniversalTime():HH:mm} UTC");
        var age = now - e.LastReportAt.Value;
        // Due a little early rather than one check-in late: the next check-in would otherwise add up to CheckMinutes.
        var due = TimeSpan.FromHours(cfg.ReportHours) - TimeSpan.FromMinutes(cfg.CheckEvery / 2.0);
        return age >= due ? (true, $"regular report (every {cfg.ReportHours} h)") : (false, "nothing due");
    }

    /// <summary>When the next full report is expected, for the device page.</summary>
    public static DateTimeOffset? NextReport(AgentEnrollmentEntity e, AgentConfig cfg, DateTimeOffset now)
    {
        if (e.LastReportAt is null || e.ReportRequestedAt is not null || e.FastUntil > now) return now;
        return e.LastReportAt.Value + TimeSpan.FromHours(cfg.ReportHours);
    }

    /// <summary>
    /// The agent is older, an update was requested or updates are automatic, and the device allows updates from TopFeed
    /// (agents before 1.5 do not say; they updated before the switch existed).
    /// </summary>
    public static bool WantsUpdate(AgentEnrollmentEntity e, AgentConfig cfg, string latest) =>
        AgentVersions.IsOlder(e.AgentVersion, latest) && (e.UpdateRequestedAt is not null || cfg.AutoUpdate) && e.AllowsUpdate != false;
}

public static class AgentVersions
{
    /// <summary>True when <paramref name="version"/> is a valid version below <paramref name="latest"/>. Unknown versions are not "older".</summary>
    public static bool IsOlder(string? version, string latest) =>
        Version.TryParse(version, out var v) && Version.TryParse(latest, out var l) && v < l;

    /// <summary>Agents before 1.3 report on their own timer and do not check in.</summary>
    public static bool ChecksIn(string? version) => Version.TryParse(version, out var v) && v >= new Version(1, 3, 0);

    /// <summary>Agents from 1.4 pin TopFeed's signing key and check signed scripts and answers.</summary>
    public static bool Signs(string? version) => Version.TryParse(version, out var v) && v >= new Version(1, 4, 0);

    /// <summary>Agents from 1.5 report whether the device allows updates and extensions from TopFeed.</summary>
    public static bool HasSwitches(string? version) => Version.TryParse(version, out var v) && v >= new Version(1, 5, 0);

    /// <summary>Agents from 1.8 collect accounts and access, and say whether the device allows it.</summary>
    public static bool HasAccess(string? version) => Version.TryParse(version, out var v) && v >= new Version(1, 8, 0);

    /// <summary>Agents from 1.9 also report on their own when a check-in finds that the installed software changed.</summary>
    public static bool ReportsChanges(string? version) => Version.TryParse(version, out var v) && v >= new Version(1, 9, 0);
}

public sealed partial class AgentEnrollmentService
{
    /// <summary>Records the check-in and answers whether a report (or an update) is due.</summary>
    public async Task<CheckInAnswer> CheckInAsync(Guid enrollmentId, CheckInRequest req, string latestVersion, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cfg = await settings.AgentAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == enrollmentId, ct);
        // Removed between authentication and here (a waiting request that expired): nothing is due; the next
        // check-in is told to enrol again.
        if (e is null) return new CheckInAnswer(false, "not accepted", cfg.CheckEvery, false, latestVersion, []);
        e.LastCheckInAt = now;
        e.LastContactAt = now;
        if (Clip(req.AgentVersion, 40) is { } version) e.AgentVersion = version;
        if (Clip(req.Server, 300) is { } server && AgentAddress.Check(server) is null) e.LastServerUrl = AgentAddress.Clean(server);
        // Agents before 1.4 send neither: their values stay empty, which the device page shows as "no TopFeed key".
        var signs = AgentVersions.Signs(e.AgentVersion);
        e.SigningKeyId = signs ? req.SafeKeyId : null;
        e.UpdateMode = signs && CheckInRequest.UpdateModes.Contains(req.UpdateMode) ? req.UpdateMode : null;
        var switches = AgentVersions.HasSwitches(e.AgentVersion);
        e.Platform = switches && AgentExtensions.AgentPlatforms.Contains(req.Platform) ? req.Platform : null;
        e.AllowsUpdate = switches ? req.AllowUpdate == true : null;
        e.AllowsExtensions = switches ? req.AllowExtensions == true : null;
        e.CollectsAccess = AgentVersions.HasAccess(e.AgentVersion) ? req.CollectAccess == true : null;
        if (e.UpdateRequestedAt is not null && !AgentVersions.IsOlder(e.AgentVersion, latestVersion)) e.UpdateRequestedAt = null;
        if (e.FastUntil <= now) e.FastUntil = null;
        var (report, reason) = Decide(e, cfg, now);
        // Only an approved agent is told to replace itself: a waiting registration can come from anyone.
        var update = e.Status == "approved" && AgentSchedule.WantsUpdate(e, cfg, latestVersion);
        await db.SaveChangesAsync(ct);
        var servers = cfg.Addresses.Where(a => a.Fallback && AgentAddress.Check(a.Url) is null).Select(a => AgentAddress.Clean(a.Url)).Distinct().ToList();
        // Extensions only for approved devices that allow them: a pending registration can come from anyone.
        var extensions = e.Status == "approved" && e.AllowsExtensions == true
            ? AgentExtensions.Manifest((await settings.ExtensionsAsync(ct)).Extensions, e.Platform, e.Hostname)
            : null;
        return new CheckInAnswer(report, update ? "update available, " + reason : reason, cfg.CheckEvery, update, latestVersion, servers, extensions, cfg.CollectAccess);
    }

    /// <summary>
    /// The script of an extension for this agent: approved, allows extensions, and the extension applies to its platform
    /// and host name. Null otherwise.
    /// </summary>
    public async Task<AgentExtension?> ExtensionForAsync(Guid enrollmentId, string name, CancellationToken ct = default)
    {
        if (!AgentExtensions.ValidName(name)) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == enrollmentId, ct);
        if (e is null || e.Status != "approved" || e.AllowsExtensions != true) return null;
        return (await settings.ExtensionsAsync(ct)).Extensions.FirstOrDefault(x => x.Name == name && AgentExtensions.AppliesTo(x, e.Platform, e.Hostname));
    }

    private static (bool, string) Decide(AgentEnrollmentEntity e, AgentConfig cfg, DateTimeOffset now) =>
        e.Status == "approved" || e.Status == "pending" ? AgentSchedule.Decide(e, cfg, now) : (false, "not accepted");

    /// <summary>A full inventory arrived (processed, queued or held for approval).</summary>
    /// <param name="notes">The warnings and errors it brought (<see cref="AgentNotes.Clean"/>); null from agents before 1.8.</param>
    public async Task ReportedAsync(Guid enrollmentId, string? agentVersion, CancellationToken ct = default, string? hostname = null,
        IReadOnlyList<AgentNote>? notes = null)
    {
        var now = DateTimeOffset.UtcNow;
        var version = Clip(agentVersion, 40);
        var host = Clip(hostname, 255);
        var notesJson = notes is null ? null : Json.Write(notes);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.AgentEnrollments.Where(e => e.Id == enrollmentId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.LastReportAt, now)
            .SetProperty(e => e.LastContactAt, now)
            .SetProperty(e => e.ReportRequestedAt, (DateTimeOffset?)null)
            .SetProperty(e => e.ReportRequestedBy, (string?)null)
            .SetProperty(e => e.LastRefusal, (string?)null)
            .SetProperty(e => e.LastRefusedAt, (DateTimeOffset?)null)
            .SetProperty(e => e.AgentVersion, e => version ?? e.AgentVersion)
            .SetProperty(e => e.Hostname, e => host ?? e.Hostname)
            .SetProperty(e => e.NotesJson, notesJson), ct);
    }

    /// <summary>Keeps why an inventory of the agent was refused, for the Agent approvals page and the device page.</summary>
    public async Task RefusedAsync(Guid enrollmentId, string reason, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var text = Clip(reason, 1000);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.AgentEnrollments.Where(e => e.Id == enrollmentId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.LastRefusal, text)
            .SetProperty(e => e.LastRefusedAt, now)
            .SetProperty(e => e.LastContactAt, now), ct);
    }

    /// <summary>The agent sends its inventory at its next check-in.</summary>
    public Task<bool> RequestReportAsync(Guid id, string user, CancellationToken ct = default) =>
        ChangeAsync(id, user, e => { e.ReportRequestedAt = DateTimeOffset.UtcNow; e.ReportRequestedBy = user; }, "report requested", ct);

    /// <summary>Reports on every check-in for <see cref="AgentSchedule.FastDuration"/>, or back to normal with <paramref name="on"/> false.</summary>
    public Task<bool> SetFastAsync(Guid id, bool on, string user, CancellationToken ct = default) =>
        ChangeAsync(id, user, e => e.FastUntil = on ? DateTimeOffset.UtcNow + AgentSchedule.FastDuration : null,
            on ? $"faster reports for {AgentSchedule.FastDuration.TotalHours:0} hours" : "faster reports stopped", ct);

    /// <summary>The agent replaces its script with the server's at the next check-in.</summary>
    public Task<bool> RequestUpdateAsync(Guid id, bool on, string user, CancellationToken ct = default) =>
        ChangeAsync(id, user, e => e.UpdateRequestedAt = on ? DateTimeOffset.UtcNow : null, on ? "update requested" : "update request withdrawn", ct);

    private async Task<bool> ChangeAsync(Guid id, string user, Action<AgentEnrollmentEntity> change, string what, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.AgentEnrollments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null || e.Status is not ("approved" or "pending")) return false;
        change(e);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = AuditArea, Key = e.Hostname ?? e.AgentId, NewValue = what });
        await db.SaveChangesAsync(ct);
        return true;
    }
}

/// <summary>How an agent can replace itself, from what it reported at its last check-in.</summary>
public enum AgentUpdatePath
{
    /// <summary>Before 1.3: no check-in, updated only by running the install command again.</summary>
    NoCheckIn,
    /// <summary>1.3: updates over a verified connection only; TopFeed does not know whether it checks the certificate.</summary>
    BeforeSigning,
    /// <summary>1.4 or later, but no check-in with this information yet.</summary>
    NotReported,
    /// <summary>Checks TopFeed's signature with the current key.</summary>
    Signed,
    /// <summary>Checks the signature with an older key TopFeed still has; it gets the current key at its next check-in.</summary>
    OlderKey,
    /// <summary>Trusts a key TopFeed does not have (for example after a new database): rejects everything until reinstalled.</summary>
    UnknownKey,
    /// <summary>No TopFeed key (or no openssl), but checks the server certificate.</summary>
    VerifiedConnection,
    /// <summary>No TopFeed key and the certificate check is off: does not replace itself.</summary>
    NotPossible,
}

public static class AgentTrust
{
    public static AgentUpdatePath Path(AgentEnrollmentEntity e, string currentKeyId, IReadOnlyCollection<string> knownKeyIds)
    {
        if (!AgentVersions.ChecksIn(e.AgentVersion)) return AgentUpdatePath.NoCheckIn;
        if (!AgentVersions.Signs(e.AgentVersion)) return AgentUpdatePath.BeforeSigning;
        return e.UpdateMode switch
        {
            "signed" when e.SigningKeyId == currentKeyId => AgentUpdatePath.Signed,
            "signed" when e.SigningKeyId is not null && knownKeyIds.Contains(e.SigningKeyId) => AgentUpdatePath.OlderKey,
            "signed" => AgentUpdatePath.UnknownKey,
            "tls" => AgentUpdatePath.VerifiedConnection,
            "none" => AgentUpdatePath.NotPossible,
            _ => AgentUpdatePath.NotReported,
        };
    }

    /// <summary>TopFeed can ask the agent to update itself (it may still refuse, see <see cref="Describe"/>).</summary>
    public static bool CanUpdate(AgentUpdatePath p) => p is not (AgentUpdatePath.NoCheckIn or AgentUpdatePath.UnknownKey or AgentUpdatePath.NotPossible);

    public static string Describe(AgentUpdatePath p, string? keyId) => p switch
    {
        AgentUpdatePath.NoCheckIn => "Only by running the install command again (agents before 1.3)",
        AgentUpdatePath.BeforeSigning => "Only if the agent checks the server certificate (agents before 1.4 do not check TopFeed's signature)",
        AgentUpdatePath.NotReported => "Known after the next check-in",
        AgentUpdatePath.Signed => $"Checks TopFeed's signature (key {keyId})",
        AgentUpdatePath.OlderKey => $"Checks TopFeed's signature with an older key ({keyId}); it gets the current key at its next check-in",
        AgentUpdatePath.UnknownKey => $"Not possible: the agent trusts a key TopFeed does not have ({keyId ?? "unknown"}). Run the install command on the device again",
        AgentUpdatePath.VerifiedConnection => "Over a verified connection only (no TopFeed key on the device, or openssl is missing)",
        AgentUpdatePath.NotPossible => "Not possible: the certificate check is off and the agent has no TopFeed key. Run the install command on the device again",
        _ => "-",
    };
}
