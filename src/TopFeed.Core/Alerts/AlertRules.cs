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
}

public enum AlertChannel { Email, TopdeskIncident, Both, Off }

public sealed record AlertCandidate(AlertType Type, string DedupKey, string Title, string Details, Guid? DeviceId = null);

/// <summary>Activity view of a device for the daily job (spec 10).</summary>
public sealed record DeviceActivity
{
    public required Guid DeviceId { get; init; }
    public required string Name { get; init; }
    public TemplateKind Template { get; init; }
    public ServerType ServerType { get; init; }
    public bool IsMobile { get; init; }
    public bool IsVdiNonPersistent { get; init; }
    public bool IgnoreDynamicSync { get; init; }
    public DateOnly? SuppressAlertsUntil { get; init; }
    /// <summary>TOPdesk status, e.g. "in use", "in stock", "archived".</summary>
    public string? TopdeskStatus { get; init; }
    /// <summary>Last activity from strong-linked, non-superseded records of sources not in outage.</summary>
    public DateTimeOffset? LastStrongSeen { get; init; }
    /// <summary>Freshest-record disable signals per source.</summary>
    public IReadOnlyList<(SourceKind Source, DisableSignal Signal)> DisableSignals { get; init; } = [];
    /// <summary>Whether the device is still expected to be AD-joined (Intune join type hybrid or agent reports domain).</summary>
    public bool ExpectedAdJoined { get; init; } = true;
    /// <summary>Last activity per source (including weak links: Splashtop, Falcon), for ghost detection.</summary>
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
    public IReadOnlySet<string> InactiveStatuses { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "archived", "inactive", "inaktiv", "disposed", "ausgemustert" };
}

public static class AlertRules
{
    public static IEnumerable<AlertCandidate> Evaluate(DeviceActivity d, DateTimeOffset now, InactivitySettings s)
    {
        if (d.IgnoreDynamicSync || d.IsVdiNonPersistent) yield break;
        if (d.SuppressAlertsUntil is { } until && DateOnly.FromDateTime(now.UtcDateTime) <= until) yield break;

        var inUse = d.TopdeskStatus is null || s.InUseStatuses.Contains(d.TopdeskStatus);
        var inactiveInTopdesk = d.TopdeskStatus is not null && s.InactiveStatuses.Contains(d.TopdeskStatus);

        // Hard disable signals (containment is never one; adapters do not emit it).
        var disable = d.DisableSignals
            .Where(x => x.Source != SourceKind.ActiveDirectory || d.ExpectedAdJoined)
            .OrderBy(x => x.Signal.Since ?? now)
            .FirstOrDefault();

        // 10.1 inactivity
        if (inUse)
        {
            var threshold = d.IsMobile ? s.Mobile
                : d.Template == TemplateKind.Server ? (d.ServerType == ServerType.Virtual ? s.VirtualServer : s.BareMetalServer)
                : s.Computer;
            // A device that sources know but that none of them has reported as active (a VM that was never powered on
            // while TopFeed watched, or a device known only by Splashtop or by name) is measured from when it was linked.
            var reference = d.LastStrongSeen ?? (d.LinkedSources.Count > 0 ? d.FirstLinkedAt : null);
            var silent = reference is null ? (TimeSpan?)null : now - reference.Value;
            if (disable.Signal is not null)
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: disabled in {disable.Source}",
                    $"{disable.Signal.Reason} since {disable.Signal.Since:yyyy-MM-dd}. Check for retirement.", d.DeviceId);
            }
            else if (silent > threshold && d.LastStrongSeen is not null)
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: no activity for {(int)silent.Value.TotalDays} days",
                    $"Last seen {d.LastStrongSeen:yyyy-MM-dd}. Threshold {(int)threshold.TotalDays} days. Check for retirement.", d.DeviceId);
            }
            else if (silent > threshold)
            {
                yield return new AlertCandidate(AlertType.DeviceInactive, $"inactive:{d.DeviceId}",
                    $"{d.Name}: no activity reported for {(int)silent.Value.TotalDays} days",
                    $"Known to {string.Join(", ", d.LinkedSources.Order())} since {reference:yyyy-MM-dd}, but none of them has reported the device as active "
                    + "(for example a powered-off VM, or a device known only to Splashtop or only by name). "
                    + $"Threshold {(int)threshold.TotalDays} days. Check for retirement.", d.DeviceId);
            }

            // 10.2 case A: in TOPdesk, no source knows it, for longer than the configured wait. A device that sources know
            // but have not seen for a long time is DeviceInactive, not TopdeskOnly (avoids double alerts).
            var orphanSince = d.LastSourceContact ?? d.KnownSince;
            if (d.LinkedSources.Count == 0 && orphanSince is { } o && now - o > s.TopdeskOnlyAfter)
            {
                yield return new AlertCandidate(AlertType.TopdeskOnly, $"topdesk_only:{d.DeviceId}",
                    $"{d.Name}: in TOPdesk but in no source",
                    (d.LastSourceContact is null ? $"No source has reported it since TopFeed has known it ({o:yyyy-MM-dd})."
                        : $"No source has reported it since {o:yyyy-MM-dd}.")
                    + " Retire the asset or set the ignore flag in TOPdesk.", d.DeviceId);
            }
        }

        // 10.2 case C: agent gap. A Windows computer or server that another source (Intune, AD, vCenter, Splashtop) saw
        // in the last 7 days, but neither the CrowdStrike sensor nor the push agent for longer than the grace period.
        // Mobile and non-persistent VDI are excluded.
        if (inUse && disable.Signal is null && d.IsWindows && !d.IsMobile)
        {
            var alive = d.LastSeenBySource.Where(x => x.Key is not (SourceKind.CrowdStrike or SourceKind.PushAgent or SourceKind.Topdesk)
                                                      && now - x.Value <= TimeSpan.FromDays(7)).ToList();
            var protectedSeen = new[] { SourceKind.CrowdStrike, SourceKind.PushAgent }
                .Select(k => d.LastSeenBySource.TryGetValue(k, out var t) ? t : (DateTimeOffset?)null).Max();
            var gapSince = protectedSeen ?? d.KnownSince;
            if (alive.Count > 0 && gapSince is { } g && now - g > s.AgentGapAfter)
            {
                var m = alive.Max(x => x.Value);
                var by = string.Join(", ", alive.Select(x => x.Key).Order());
                yield return new AlertCandidate(AlertType.AgentGap, $"agent_gap:{d.DeviceId}",
                    $"{d.Name}: no CrowdStrike sensor or push agent",
                    protectedSeen is null
                        ? $"Active in {by} (last {m:yyyy-MM-dd}) but never reported by CrowdStrike or the push agent. Install the sensor or agent."
                        : $"Active in {by} (last {m:yyyy-MM-dd}) but CrowdStrike and the push agent last reported on {protectedSeen:yyyy-MM-dd}.",
                    d.DeviceId);
            }
        }

        // 10.2 case B: ghost device
        var disabledLongEnough = disable.Signal?.Since is { } since && now - since >= s.GhostDisableHeld;
        if (inactiveInTopdesk || disabledLongEnough)
        {
            var reference = disable.Signal?.Since ?? DateTimeOffset.MinValue;
            foreach (var tool in new[] { SourceKind.Splashtop, SourceKind.CrowdStrike })
            {
                if (d.LastSeenBySource.TryGetValue(tool, out var seen) && now - seen <= TimeSpan.FromDays(7)
                    && (inactiveInTopdesk || seen - reference >= s.GhostActivityAfterDisable))
                {
                    yield return new AlertCandidate(AlertType.GhostDevice, $"ghost:{d.DeviceId}:{tool}",
                        $"Ghost device {d.Name}: still active in {tool}",
                        inactiveInTopdesk
                            ? $"Inactive in TOPdesk ({d.TopdeskStatus}) but {tool} saw it on {seen:yyyy-MM-dd}. Clean up agent and licence."
                            : $"Disabled in {disable.Source} since {reference:yyyy-MM-dd} but {tool} saw it on {seen:yyyy-MM-dd}.",
                        d.DeviceId);
                }
            }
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
