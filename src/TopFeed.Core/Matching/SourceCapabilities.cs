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
    public static SourceCapabilities For(SourceKind kind) => kind switch
    {
        SourceKind.PushAgent => new(true, true, true, true, false),
        SourceKind.Intune => new(true, true, true, true, false),
        SourceKind.CrowdStrike => new(true, true, true, true, false),
        SourceKind.VCenter => new(true, true, true, true, false),
        SourceKind.Azure => new(true, true, true, true, false),
        SourceKind.ActiveDirectory => new(false, true, true, true, true),
        SourceKind.Splashtop => new(false, true, false, false, true),
        SourceKind.Topdesk => new(true, false, false, false, false),
        _ => new(false, false, false, false, true),
    };
}
