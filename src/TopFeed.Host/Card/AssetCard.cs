using TopFeed.Core.Model;

namespace TopFeed.Host.Card;

/// <summary>What a card inside TOPdesk shows. Everything on it can be seen by whoever has the card key of the asset.</summary>
public abstract record AssetCard(string Name);

/// <summary>The card of a hardware asset.</summary>
public sealed record DeviceAssetCard(string Name, Guid DeviceId) : AssetCard(Name)
{
    public string Kind { get; init; } = "";
    public string Activity { get; init; } = "";
    public DateTimeOffset? LastSeen { get; init; }
    /// <summary>Label and value, only those with a value: first what a service desk needs at once, the frame is often low.</summary>
    public IReadOnlyList<(string Label, string Value)> Facts { get; init; } = [];
    /// <summary>Remote session, web console and the page of the manufacturer.</summary>
    public IReadOnlyList<Infrastructure.Integrations.DeviceLink> Links { get; init; } = [];
    /// <summary>Drive encryption, TPM, Secure Boot and compliance: label and value, only what a source reports.</summary>
    public IReadOnlyList<(string Label, string Value)> Security { get; init; } = [];
    /// <summary>Remote access and firewall: empty unless an admin put them on the card, or when the agent does not report them.</summary>
    public IReadOnlyList<(string Label, string Value, string Help)> RemoteAccess { get; init; } = [];
    public IReadOnlyList<CardSource> Sources { get; init; } = [];
    /// <summary>When the push agent last asked for instructions, which it does more often than it reports.</summary>
    public DateTimeOffset? AgentCheckIn { get; init; }
    /// <summary>Protection or agent that is set up in TopFeed but does not know this device.</summary>
    public IReadOnlyList<string> Missing { get; init; } = [];
    public IReadOnlyList<CardVolume> Volumes { get; init; } = [];
    public string? VolumesFrom { get; init; }
    public IReadOnlyList<CardAlert> Alerts { get; init; } = [];
    public IReadOnlyList<CardChange> Changes { get; init; } = [];
    /// <summary>The names in DNS that lead to the device, those with an address first; <see cref="DnsNameCount"/> has all.</summary>
    public IReadOnlyList<(string Name, string PointsTo)> DnsNames { get; init; } = [];
    public int DnsNameCount { get; init; }
    public CardPlacement? RunsOn { get; init; }
    /// <summary>The first virtual machines on this host by hostname, or by the name in TOPdesk without one; <see cref="MachineCount"/> has all.</summary>
    public IReadOnlyList<string> Machines { get; init; } = [];
    public int MachineCount { get; init; }
}

public sealed record CardSource(SourceKind Source, DateTimeOffset? LastSeen);

/// <param name="UsedPercent">Null when the source does not say how full it is.</param>
public sealed record CardVolume(string Name, string? Size, int? UsedPercent);

public sealed record CardAlert(string Title, DateTimeOffset Since, bool Acknowledged);

public sealed record CardChange(string Field, string Old, string New, DateTimeOffset At);

/// <param name="Host">The hostname of the host, or its name in TOPdesk without one. Null when the host is not in TOPdesk.</param>
public sealed record CardPlacement(string? Host, string? Cluster, DateTimeOffset Since);

/// <summary>The card of a software asset: one version of a product.</summary>
public sealed record SoftwareAssetCard(string Name, Guid ProductId, string Product, string Version) : AssetCard(Name)
{
    public string? Publisher { get; init; }
    public int Devices { get; init; }
    /// <summary>Devices per week, oldest first, without gaps; null for a week in which TopFeed recorded nothing.</summary>
    public IReadOnlyList<(DateOnly Week, int? Devices)> Weeks { get; init; } = [];
    /// <summary>The other versions of the product that devices have, the most used first; <see cref="OtherCount"/> has all.</summary>
    public IReadOnlyList<(string Version, int Devices)> Others { get; init; } = [];
    public int OtherCount { get; init; }
}
