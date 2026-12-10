namespace TopFeed.Core.Relations;

public enum RelationTarget { Host, Cluster }

/// <summary>VM placement history entry (from vCenter).</summary>
public sealed record Placement(string HostRecordId, string? Cluster, DateTimeOffset Since);

/// <summary>
/// Hypervisor ↔ VM relation (spec 16.3). vMotion moves VMs often, so the TOPdesk relation follows a new placement
/// only after it has been stable for <paramref name="stableFor"/>.
/// </summary>
public static class PlacementDebouncer
{
    /// <summary>Returns the parent (host record ID or cluster name) that TOPdesk should show, or null to keep the current one.</summary>
    public static string? DesiredParent(Placement current, string? currentlyLinkedParent, DateTimeOffset now, TimeSpan stableFor, RelationTarget target)
    {
        var parent = target == RelationTarget.Cluster ? current.Cluster ?? current.HostRecordId : current.HostRecordId;
        if (parent == currentlyLinkedParent) return null;
        if (currentlyLinkedParent is null) return parent; // first link immediately
        return now - current.Since >= stableFor ? parent : null;
    }
}
