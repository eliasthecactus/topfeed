using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Agent;

/// <summary>
/// The texts of the "Push agent" card on the device page. A registration that waits for approval, or one that has not
/// checked in yet, has empty values: they are not known yet, which is not the same as "an old agent".
/// </summary>
public static class AgentCard
{
    public const string NotKnownYet = "Known after the next check-in";

    public static string Registration(AgentEnrollmentEntity e) =>
        e.Status == "approved" ? "Approved" : $"Waiting for approval (registered {Fmt.Ago(e.RequestedAt)})";

    public static string LastCheckIn(AgentEnrollmentEntity e) =>
        !AgentVersions.ChecksIn(e.AgentVersion) && Version.TryParse(e.AgentVersion, out _) ? "Does not check in (agents before 1.3)"
        : e.LastCheckInAt is { } at ? $"{Fmt.Ago(at)} ({Fmt.Time(at)})"
        : $"None since it registered {Fmt.Ago(e.RequestedAt)}";

    public static string LastReport(AgentEnrollmentEntity e)
    {
        var accepted = e.LastReportAt is { } r ? $"{Fmt.Ago(r)} ({Fmt.Time(r)})" : null;
        if (e.LastRefusedAt is { } refused && (e.LastReportAt is null || refused > e.LastReportAt))
            return $"Refused {Fmt.Ago(refused)}: {e.LastRefusal}" + (accepted is null ? "" : $". Last accepted {accepted}");
        if (accepted is not null) return accepted;
        if (e.Status == "pending") return "None received yet";
        // Approved agents whose last report came before TopFeed kept the time of reports.
        return e.LastContactAt is null ? "-" : $"Before this TopFeed version, last contact {Fmt.Ago(e.LastContactAt)}";
    }

    public static string Updates(AgentEnrollmentEntity e) => e.AllowsUpdate switch
    {
        true => "Allowed",
        false => "Not allowed by the device (install option -AllowUpdate / --allow-update)",
        null => BeforeSwitches(e) ? "Allowed (agent before 1.5, no setting)" : NotKnownYet,
    };

    public static string Extensions(AgentEnrollmentEntity e) => e.AllowsExtensions switch
    {
        true => "Runs the extensions from the Extensions page",
        false => "Not allowed by the device (install option -AllowExtensions / --allow-extensions)",
        null => BeforeSwitches(e) ? "Not supported (agent before 1.5)" : NotKnownYet,
    };

    public static string Access(AgentEnrollmentEntity e, AgentConfig cfg) => e.CollectsAccess switch
    {
        true when cfg.CollectAccess => "Collected (Accounts and access tab)",
        true => "Allowed by the device, but TopFeed does not take them (Agent deployment page, Schedule and updates)",
        false => "Not allowed by the device (install option -CollectAccess / --collect-access)",
        null => Version.TryParse(e.AgentVersion, out _) && !AgentVersions.HasAccess(e.AgentVersion) ? "Not supported (agent before 1.8)" : NotKnownYet,
    };

    public static string Update(AgentEnrollmentEntity e) =>
        e.AllowsUpdate == false ? $"Requested {Fmt.Ago(e.UpdateRequestedAt)}, but the device does not allow updates from TopFeed"
        : e.Status != "approved" ? $"Requested {Fmt.Ago(e.UpdateRequestedAt)}, runs at the first check-in after approval"
        : $"Requested {Fmt.Ago(e.UpdateRequestedAt)}, runs at the next check-in";

    /// <summary>The agent says it is older than 1.5, so it has no switches. An unknown version or one not checked in yet does not.</summary>
    private static bool BeforeSwitches(AgentEnrollmentEntity e) =>
        Version.TryParse(e.AgentVersion, out _) && !AgentVersions.HasSwitches(e.AgentVersion);
}
