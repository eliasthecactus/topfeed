using TopFeed.Core.Classification;
using TopFeed.Core.Model;

namespace TopFeed.Core.Alerts;

/// <summary>Alert types (spec 9.3). Informational changes never produce alerts.</summary>
public enum AlertType
{
    UnknownDevice,
    MatchConflict,
    HardwareChange,
    HostnameUncorroborated,
    DeviceInactive,
    TopdeskOnly,
    GhostDevice,
    AgentGap,
    SecurityPostureMismatch,
    SyncFailure,
    Anomaly,
    ManualChangeConflict,
    /// <summary>Push agents that registered without an enrollment key and wait for an admin.</summary>
    AgentApprovalPending,
    /// <summary>An uploaded server certificate or trusted CA certificate expires soon or has expired.</summary>
    CertificateExpiry,
    /// <summary>A routing rule says the device belongs in another TOPdesk template than the one it is in.</summary>
    WrongTemplate,
    /// <summary>One source (Splashtop) lists several computers with the same serial number.</summary>
    DuplicateSerial,
    /// <summary>A value TopFeed cannot write to TOPdesk (no dropdown option for it, or TOPdesk refuses it). One alert per field and value.</summary>
    ValueNotWritten,
    /// <summary>The push agent logged errors on the device and sent them with its last report (agent 1.8 and later).</summary>
    AgentErrors,
    /// <summary>An integration proxy registered and waits for an admin.</summary>
    ProxyApprovalPending,
    /// <summary>TopFeed has not heard from an approved integration proxy for a while.</summary>
    ProxySilent,
}

/// <summary>The three groups of TOPdesk statuses TopFeed checks. Other statuses (for example "in stock") are left alone.</summary>
public enum TopdeskState { Active, Inactive, Retired, Other }

/// <summary>What the sources show for a device.</summary>
public enum SeenState { Active, Inactive, NoSource }

public enum AlertChannel { Email, TopdeskIncident, Both, Off }

public sealed record AlertCandidate(AlertType Type, string DedupKey, string Title, string Details, Guid? DeviceId = null);

/// <summary>Activity view of a device for the daily job (spec 10).</summary>
public sealed record DeviceActivity
{
    public required Guid DeviceId { get; init; }
    public required string Name { get; init; }
    /// <summary>What the device is by its data.</summary>
    public DeviceType Type { get; init; }
    public ServerType ServerType { get; init; }
    public bool IsMobile { get; init; }
    public bool IgnoreDynamicSync { get; init; }
    public DateOnly? SuppressAlertsUntil { get; init; }
    /// <summary>TOPdesk status, e.g. "in use", "in stock", "archived".</summary>
    public string? TopdeskStatus { get; init; }
    /// <summary>When TopFeed noticed that the TOPdesk status changed. Null when it has not changed since TopFeed knows the asset.</summary>
    public DateTimeOffset? TopdeskStatusChangedAt { get; init; }
    /// <summary>Last activity from strong-linked, non-superseded records of sources not in outage.</summary>
    public DateTimeOffset? LastStrongSeen { get; init; }
    /// <summary>Freshest-record disable signals per source.</summary>
    public IReadOnlyList<(SourceKind Source, DisableSignal Signal)> DisableSignals { get; init; } = [];
    /// <summary>Whether the device is still expected to be AD-joined (Intune join type hybrid or agent reports domain).</summary>
    public bool ExpectedAdJoined { get; init; } = true;
    /// <summary>Last activity per source (including weak links), for ghost detection.</summary>
    public IReadOnlyDictionary<SourceKind, DateTimeOffset> LastSeenBySource { get; init; } = new Dictionary<SourceKind, DateTimeOffset>();
    /// <summary>Merged OS family is Windows (agent gap applies to Windows devices only).</summary>
    public bool IsWindows { get; init; }
    /// <summary>When TopFeed first knew the device (agent gap needs the gap to last longer than the grace period).</summary>
    public DateTimeOffset? KnownSince { get; init; }
    /// <summary>Sources that currently have a record linked to the device, whether or not they report a last-seen date.</summary>
    public IReadOnlySet<SourceKind> LinkedSources { get; init; } = new HashSet<SourceKind>();
    /// <summary>When the oldest of the currently linked records was first received.</summary>
    public DateTimeOffset? FirstLinkedAt { get; init; }
    /// <summary>When any source last delivered a record for the device, including records that have since been deleted.</summary>
    public DateTimeOffset? LastSourceContact { get; init; }
}

/// <summary>The statuses TopFeed sets on hardware assets (Rules, Inactivity). Inactive must be in the inactive list, InUse in the in-use list.</summary>
public sealed record StatusWrites(string Inactive, string InUse);

public sealed record InactivitySettings
{
    public TimeSpan Computer { get; init; } = TimeSpan.FromDays(60);
    public TimeSpan Mobile { get; init; } = TimeSpan.FromDays(45);
    public TimeSpan BareMetalServer { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan VirtualServer { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan TopdeskOnlyAfter { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan GhostDisableHeld { get; init; } = TimeSpan.FromDays(14);
    public TimeSpan GhostActivityAfterDisable { get; init; } = TimeSpan.FromDays(7);
    /// <summary>Agent gap (10.2 case C): how long an active Windows device may be without Falcon or push agent.</summary>
    public TimeSpan AgentGapAfter { get; init; } = TimeSpan.FromDays(7);
    public IReadOnlySet<string> InUseStatuses { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "in use", "in gebrauch", "active", "aktiv" };
    /// <summary>Stored away or switched off, but still known to sources (no fresh data expected).</summary>
    public IReadOnlySet<string> InactiveStatuses { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inactive", "inaktiv" };
    /// <summary>Gone for good: expected in no source. Checked before <see cref="InactiveStatuses"/>, so a status listed in both counts as retired.</summary>
    public IReadOnlySet<string> RetiredStatuses { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "archived", "archiviert", "retired", "disposed", "ausgemustert" };
}

public static class AlertRules
{
    /// <summary>Which of the three groups the TOPdesk status belongs to. An unlisted status (for example "in stock") is not checked.</summary>
    /// <summary>
    /// The status TopFeed gives an asset, or null to leave it: an asset "in use" that the sources show as inactive gets
    /// <see cref="StatusWrites.Inactive"/>; an inactive asset that the sources show as active again gets
    /// <see cref="StatusWrites.InUse"/>, but only while it still has the status TopFeed gave it (a status someone chose
    /// stays, and the alert "still seen" asks about it). Never for an archived or excluded asset, a device in no source,
    /// or a status in none of the lists (in stock, in repair) or in the retired list.
    /// </summary>
    public static string? StatusToSet(SeenState seen, string? status, bool archived, bool excluded, string? setByTopFeed,
        InactivitySettings s, StatusWrites w)
    {
        if (archived || excluded || string.IsNullOrWhiteSpace(status) || seen == SeenState.NoSource) return null;
        var target = seen switch
        {
            SeenState.Inactive when s.InUseStatuses.Contains(status) && StatusOf(status, s) == TopdeskState.Active => w.Inactive,
            SeenState.Active when StatusOf(status, s) == TopdeskState.Inactive && string.Equals(setByTopFeed, status, StringComparison.OrdinalIgnoreCase) => w.InUse,
            _ => null,
        };
        return target is null || string.Equals(target, status, StringComparison.OrdinalIgnoreCase) ? null : target;
    }

    public static TopdeskState StatusOf(string? status, InactivitySettings s) =>
        status is null ? TopdeskState.Active
        : s.RetiredStatuses.Contains(status) ? TopdeskState.Retired
        : s.InactiveStatuses.Contains(status) ? TopdeskState.Inactive
        : s.InUseStatuses.Contains(status) ? TopdeskState.Active
        : TopdeskState.Other;

    public static TimeSpan ThresholdFor(DeviceActivity d, InactivitySettings s) =>
        d.IsMobile ? s.Mobile
        : d.Type == DeviceType.Server ? (d.ServerType == ServerType.Virtual ? s.VirtualServer : s.BareMetalServer)
        : s.Computer;

    /// <summary>Why the sources show the device as inactive, in words: the disable signal, or when it was last seen.</summary>
    public static string InactiveReason(DeviceActivity d, DateTimeOffset now, InactivitySettings s)
    {
        if (HardDisable(d, now) is { Signal: { } signal } h) return $"{h.Source} reports it as {signal.Reason}";
        var days = (int)ThresholdFor(d, s).TotalDays;
        return d.LastStrongSeen is { } seen ? $"last seen {TimeText.Minute(seen)}, more than {days} days ago" : $"not seen by any source in {days} days since it was linked";
    }

    private static (SourceKind Source, DisableSignal? Signal) HardDisable(DeviceActivity d, DateTimeOffset now) =>
        d.DisableSignals.Where(x => x.Source != SourceKind.ActiveDirectory || d.ExpectedAdJoined).OrderBy(x => x.Signal.Since ?? now).FirstOrDefault();

    /// <summary>
    /// What the sources show, independent of the TOPdesk status: no source knows the device, sources know it but have
    /// no fresh data (or report it as disabled), or it is active.
    /// </summary>
    public static SeenState Seen(DeviceActivity d, DateTimeOffset now, InactivitySettings s)
    {
        if (d.LinkedSources.Count == 0 && d.LastSeenBySource.Count == 0 && d.LastStrongSeen is null) return SeenState.NoSource;
        if (HardDisable(d, now).Signal is not null) return SeenState.Inactive;
        // A device that sources know but that none of them has reported as active (a VM that was never powered on
        // while TopFeed watched, or a device known only by name) is measured from when it was linked.
        var reference = d.LastStrongSeen ?? d.FirstLinkedAt;
        return reference is { } r && now - r > ThresholdFor(d, s) ? SeenState.Inactive : SeenState.Active;
    }

    /// <param name="today">Today in local time, for "mute alerts until" (an inclusive local date). Default: the UTC date.</param>
    public static IEnumerable<AlertCandidate> Evaluate(DeviceActivity d, DateTimeOffset now, InactivitySettings s, DateOnly? today = null)
    {
        if (d.IgnoreDynamicSync) yield break;
        if (d.SuppressAlertsUntil is { } until && (today ?? DateOnly.FromDateTime(now.UtcDateTime)) <= until) yield break;

        var topdesk = StatusOf(d.TopdeskStatus, s);
        var seen = Seen(d, now, s);
        var inUse = topdesk == TopdeskState.Active;
        var disable = HardDisable(d, now);
        var listed = d.LinkedSources.Count > 0 ? string.Join(", ", d.LinkedSources.Order()) : string.Join(", ", d.LastSeenBySource.Keys.Order());

        // Status "active" in TOPdesk, but the sources have no fresh data (10.1).
        if (inUse && seen == SeenState.Inactive)
        {
            var threshold = ThresholdFor(d, s);
            var reference = d.LastStrongSeen ?? d.FirstLinkedAt;
            var silent = reference is null ? (TimeSpan?)null : now - reference.Value;
            const string advice = "Set the status in TOPdesk to inactive, or check the device.";
            if (disable.Signal is not null)
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: disabled in {disable.Source}",
                    $"{disable.Signal.Reason}{(disable.Signal.Since is { } from ? $" since {TimeText.Minute(from)}" : "")}. {advice}", d.DeviceId);
            }
            else if (d.LastStrongSeen is not null)
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: no activity for {(int)silent!.Value.TotalDays} days",
                    $"Last seen {TimeText.Minute(d.LastStrongSeen.Value)}. Threshold {(int)threshold.TotalDays} days. {advice}", d.DeviceId);
            }
            else
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: no activity reported for {(int)silent!.Value.TotalDays} days",
                    $"Known to {listed} since {TimeText.Minute(reference!.Value)}, but none of them has reported the device as active "
                    + "(for example a powered-off VM, or a device known only by name). "
                    + $"Threshold {(int)threshold.TotalDays} days. {advice}", d.DeviceId);
            }
        }

        // Status "active" or "inactive" in TOPdesk, but no source knows the device, for longer than the configured wait
        // (10.2 case A). By definition such a device is retired.
        var orphanSince = d.LastSourceContact ?? d.KnownSince;
        if (topdesk is TopdeskState.Active or TopdeskState.Inactive && seen == SeenState.NoSource && orphanSince is { } o && now - o > s.TopdeskOnlyAfter)
        {
            yield return new AlertCandidate(AlertType.TopdeskOnly, $"topdesk_only:{d.DeviceId}",
                $"{d.Name}: {(inUse ? "in use" : "inactive")} in TOPdesk but in no source",
                (d.LastSourceContact is null ? $"No source has reported it since TopFeed has known it ({TimeText.Minute(o)})."
                    : $"No source has reported it since {TimeText.Minute(o)}.")
                + $" TOPdesk status: {d.TopdeskStatus ?? "(none)"}. Set the status to retired (or archive the asset), or set the ignore flag in TOPdesk.", d.DeviceId);
        }

        // 10.2 case C: agent gap. A Windows computer or server that another source (Intune, AD, vCenter, Azure, Splashtop) saw
        // in the last 7 days, but neither a security sensor (CrowdStrike, SentinelOne) nor the push agent for longer than the grace
        // period. Mobile devices, non-persistent VDI and OT, network and IoT devices, which run no such sensor, are excluded.
        if (inUse && disable.Signal is null && d.IsWindows && !d.IsMobile
            && d.Type is not (DeviceType.Ot or DeviceType.Network or DeviceType.Iot))
        {
            var alive = d.LastSeenBySource.Where(x => x.Key is not (SourceKind.CrowdStrike or SourceKind.SentinelOne or SourceKind.PushAgent or SourceKind.Topdesk)
                                                      && now - x.Value <= TimeSpan.FromDays(7)).ToList();
            var protectedSeen = new[] { SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.PushAgent }
                .Select(k => d.LastSeenBySource.TryGetValue(k, out var t) ? t : (DateTimeOffset?)null).Max();
            var gapSince = protectedSeen ?? d.KnownSince;
            if (alive.Count > 0 && gapSince is { } g && now - g > s.AgentGapAfter)
            {
                var m = alive.Max(x => x.Value);
                var by = string.Join(", ", alive.Select(x => x.Key).Order());
                yield return new AlertCandidate(AlertType.AgentGap, $"agent_gap:{d.DeviceId}",
                    $"{d.Name}: no security sensor or push agent",
                    protectedSeen is null
                        ? $"Active in {by} (last {TimeText.Minute(m)}) but never reported by CrowdStrike, SentinelOne or the push agent. Install the sensor or agent."
                        : $"Active in {by} (last {TimeText.Minute(m)}) but the security sensor or the push agent last reported on {TimeText.Minute(protectedSeen.Value)}.",
                    d.DeviceId);
            }
        }

        // 10.2 case B: the status says inactive or retired, but the sources disagree.
        // Fresh data: any source saw the device in the last 7 days, and after TopFeed noticed the status change.
        var fresh = d.LastSeenBySource
            .Where(x => now - x.Value <= TimeSpan.FromDays(7) && (d.TopdeskStatusChangedAt is not { } changed || x.Value > changed))
            .OrderBy(x => x.Key).ToList();
        if (topdesk is TopdeskState.Inactive or TopdeskState.Retired && fresh.Count > 0)
        {
            yield return new AlertCandidate(AlertType.GhostDevice, $"ghost:{d.DeviceId}",
                $"{d.Name}: {(topdesk == TopdeskState.Retired ? "retired" : "inactive")} in TOPdesk but still active",
                $"TOPdesk status: {d.TopdeskStatus}. Still seen by {string.Join(", ", fresh.Select(x => $"{x.Key} ({TimeText.Minute(x.Value)})"))}. "
                + "Is the device really out of use? Set the status back to in use, or remove the device from these systems (agent, licence).", d.DeviceId);
        }
        else if (topdesk == TopdeskState.Retired && seen != SeenState.NoSource)
        {
            // Retired means: in no source. Records that linger (an old AD computer account, an Intune object) should be cleaned up.
            yield return new AlertCandidate(AlertType.GhostDevice, $"ghost:{d.DeviceId}",
                $"{d.Name}: retired in TOPdesk but still listed in {listed}",
                $"TOPdesk status: {d.TopdeskStatus}. No fresh data, but the device still exists in {listed}. "
                + "Remove it there, or set the status to inactive if it is only stored away.", d.DeviceId);
        }
        else if (inUse && disable.Signal?.Since is { } since && now - since >= s.GhostDisableHeld)
        {
            // Disabled in a source for a while, but a remote tool still sees the device.
            var tools = new[] { SourceKind.Splashtop, SourceKind.CrowdStrike, SourceKind.SentinelOne }
                .Where(t => d.LastSeenBySource.TryGetValue(t, out var at) && now - at <= TimeSpan.FromDays(7) && at - since >= s.GhostActivityAfterDisable)
                .ToList();
            if (tools.Count > 0)
                yield return new AlertCandidate(AlertType.GhostDevice, $"ghost:{d.DeviceId}",
                    $"{d.Name}: disabled in {disable.Source} but still active in {string.Join(", ", tools)}",
                    $"Disabled in {disable.Source} since {TimeText.Minute(since)}, but {string.Join(" and ", tools.Select(t => $"{t} saw it on {TimeText.Minute(d.LastSeenBySource[t])}"))}.",
                    d.DeviceId);
        }
    }

    /// <summary>
    /// Security posture mismatch (spec 5.3): the push agent's self-reported disk encryption disagrees with Intune's
    /// <c>isEncrypted</c>. Returns null when either side is unknown.
    /// </summary>
    public static AlertCandidate? EvaluatePosture(Guid deviceId, string name, string? agentEncryption, string? intuneEncrypted)
    {
        var agent = ParseAgentEncryption(agentEncryption);
        bool? intune = bool.TryParse(intuneEncrypted?.Trim(), out var b) ? b : null;
        if (agent is null || intune is null || agent == intune) return null;
        return new AlertCandidate(AlertType.SecurityPostureMismatch, $"posture:{deviceId}:encryption",
            $"{name}: disk encryption differs between sources",
            $"The push agent reports encryption {(agent.Value ? "on" : "off")}, Intune reports {(intune.Value ? "encrypted" : "not encrypted")}. Check BitLocker/FileVault on the device.",
            deviceId);
    }

    /// <summary>Agent encryption is stored as the JSON the agent sent: an object with <c>os_volume</c>, or a plain "on"/"off".</summary>
    public static bool? ParseAgentEncryption(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("os_volume", out var v) || v.ValueKind != System.Text.Json.JsonValueKind.String) return null;
                text = v.GetString() ?? "";
            }
            catch (System.Text.Json.JsonException) { return null; }
        }
        text = text.Trim('"').Trim().ToLowerInvariant();
        return text switch { "on" or "true" or "encrypted" => true, "off" or "false" or "decrypted" => false, _ => null };
    }

    /// <summary>Circuit breaker (spec 9.2): more new alerts of one type than max(25, 1 % of fleet) suppresses the type.</summary>
    public static bool ExceedsCircuitBreaker(int newAlerts, int fleetSize) => newAlerts > Math.Max(25, fleetSize / 100);
}
