using TopFeed.Core.Classification;
using TopFeed.Core.Model;

namespace TopFeed.Host.Card;

/// <summary>What opens when the mouse rests on a name in the web interface: the details people look up most, on one small card.</summary>
public abstract record HoverCard;

/// <summary>The card of a device.</summary>
/// <param name="Name">The name of the asset in TOPdesk.</param>
public sealed record DeviceHoverCard(DeviceLabel Name) : HoverCard
{
    /// <summary>Template, kind and status in TOPdesk.</summary>
    public string Kind { get; init; } = "";
    public DeviceType Type { get; init; }
    public string Activity { get; init; } = "";
    /// <summary>The newest open alerts without the name of the device; <see cref="AlertCount"/> has all.</summary>
    public IReadOnlyList<string> Alerts { get; init; } = [];
    public int AlertCount { get; init; }
    /// <summary>Label and value, only those with a value. The first is the hostname, or the name of the virtual machine without one.</summary>
    public IReadOnlyList<(string Label, string Value)> Facts { get; init; } = [];
    /// <summary>The sources with a record of the device, the one that saw it last first.</summary>
    public IReadOnlyList<(SourceKind Source, bool Weak)> Sources { get; init; } = [];
    public DateTimeOffset? LastSeen { get; init; }
}

/// <summary>The card of a source on a device: how its record is linked, and what TopFeed takes from it.</summary>
public sealed record SourceHoverCard(SourceKind Source, DeviceLabel Device) : HoverCard
{
    /// <summary>Linked by the hostname only.</summary>
    public bool Weak { get; init; }
    /// <summary>How many records of this source are linked to the device. The card shows the best linked one.</summary>
    public int Records { get; init; } = 1;
    public IReadOnlyList<(string Label, string Value)> Facts { get; init; } = [];
}

/// <summary>The card of a software product.</summary>
/// <param name="Version">The version the mouse is on, when it is on one.</param>
public sealed record SoftwareHoverCard(string Product, string? Version) : HoverCard
{
    public string? Publisher { get; init; }
    /// <summary>Not tracked: TopFeed keeps no list of its devices.</summary>
    public bool Excluded { get; init; }
    /// <summary>TOPdesk assets with the product. One with two versions counts once.</summary>
    public int Devices { get; init; }
    /// <summary>Machines with the product that are not in TOPdesk.</summary>
    public int Unlinked { get; init; }
    /// <summary>The versions most devices have, and <see cref="Version"/> in any case; <see cref="VersionCount"/> has all that a device has.</summary>
    public IReadOnlyList<(string Version, int Devices)> Versions { get; init; } = [];
    public int VersionCount { get; init; }
}

/// <summary>
/// An asset as people know it. Its name in TOPdesk can be a mere number, so the hostname stands behind it, or the name of
/// the virtual machine when no source reports a hostname.
/// </summary>
public sealed record DeviceLabel(string Asset, string? Machine)
{
    /// <summary>What goes in brackets; null when it says the same as the asset.</summary>
    public string? Also => string.IsNullOrWhiteSpace(Machine) || string.Equals(Machine.Trim(), Asset.Trim(), StringComparison.OrdinalIgnoreCase) ? null : Machine.Trim();
    public override string ToString() => Also is null ? Asset : $"{Asset} ({Also})";
}
