using TopFeed.Core.Model;

namespace TopFeed.Core.Matching;

/// <summary>What a source is allowed to do (spec 2.2).</summary>
public sealed record SourceCapabilities(
    bool HasHardwareIdentifiers,
    bool CanCreateCluster,
    bool MastersFields,
    bool CountsForActivity,
    bool AttachOnly)
{
    /// <summary>
    /// Besides serial number and the IDs that the device itself reports (the push agent knows the Splashtop ID), only the
    /// same name together with the same MAC address links automatically. The same name alone is a suggestion that a person
    /// confirms, whatever else fits.
    /// </summary>
    public bool NameNeedsMac { get; init; }

    public static SourceCapabilities For(SourceKind kind) => kind switch
    {
        SourceKind.PushAgent => new(true, true, true, true, false),
        SourceKind.Intune => new(true, true, true, true, false),
        SourceKind.CrowdStrike => new(true, true, true, true, false),
        SourceKind.SentinelOne => new(true, true, true, true, false),
        SourceKind.VCenter => new(true, true, true, true, false),
        SourceKind.Azure => new(true, true, true, true, false),
        SourceKind.ActiveDirectory => new(false, true, true, true, true),
        SourceKind.Splashtop => new(false, true, true, true, true) { NameNeedsMac = true },
        // Names in Tenable OT Security are often labels ("PLC #12"), and it hears devices on the network instead of asking
        // them: a serial number links, otherwise only the name together with the MAC address.
        SourceKind.TenableOt => new(false, true, true, true, false) { NameNeedsMac = true },
        SourceKind.Topdesk => new(true, false, false, false, false),
        _ => new(false, false, false, false, true),
    };
}
