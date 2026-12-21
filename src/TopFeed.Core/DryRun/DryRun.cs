namespace TopFeed.Core.DryRun;

/// <summary>Every outward-facing action TopFeed can take (spec 18).</summary>
public enum WriteKind
{
    TopdeskFieldUpdate,
    TopdeskAssetCreate,
    TopdeskSoftwareAssetCreate,
    TopdeskSoftwareAssetStatus,
    /// <summary>Archiving or deleting a software asset no device has any more, and the mark that allows it.</summary>
    TopdeskSoftwareAssetRemove,
    TopdeskSoftwareGrid,
    /// <summary>The TOPdesk links between a software asset and the devices that have it.</summary>
    TopdeskSoftwareLinks,
    TopdeskRelation,
    /// <summary>The grid on a hardware asset that lists the sources the device is in.</summary>
    TopdeskSourcesGrid,
    /// <summary>The grid on a hardware asset that lists the software installed on the device.</summary>
    TopdeskInstalledSoftwareGrid,
    TopdeskNetworkGrid,
    TopdeskDrivesGrid,
    TopdeskAccountsGrid,
    /// <summary>The status of a hardware asset: in use or inactive, by what the sources show.</summary>
    TopdeskAssetStatus,
    TopdeskIncident,
    Email,
}

/// <summary>Dry-run configuration: global switch, per integration, per write kind.</summary>
public sealed record DryRunSettings
{
    /// <summary>Fresh installations start in global dry run.</summary>
    public bool Global { get; init; } = true;
    public IReadOnlySet<string> Integrations { get; init; } = new HashSet<string>();
    public IReadOnlySet<WriteKind> Kinds { get; init; } = new HashSet<WriteKind>();

    /// <summary>
    /// True when the action must only be recorded. An action caused by data of an integration in dry run is also dry.
    /// </summary>
    public bool IsDry(WriteKind kind, IEnumerable<string>? causingIntegrations = null) =>
        Global || Kinds.Contains(kind) || (causingIntegrations?.Any(Integrations.Contains) ?? false);
}

/// <summary>An action that was executed or, in dry run, only planned.</summary>
public sealed record PlannedAction(
    WriteKind Kind,
    string Target,
    string Summary,
    string? Before,
    string? After,
    string? Reason,
    Guid? DeviceId = null,
    IReadOnlyList<string>? CausingIntegrations = null);
