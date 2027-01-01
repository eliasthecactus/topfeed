using TopFeed.Core.Alerts;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Search;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Assistants;

/// <summary>What AI assistants may read. Stored as the setting "assistants".</summary>
public sealed record AssistantConfig
{
    /// <summary>Off until an admin switches it on: what an assistant reads goes to the provider of its model.</summary>
    public bool Enabled { get; init; }
    /// <summary>
    /// What is kept from assistants: <see cref="AssistantAccess.FieldKey"/> and <see cref="AssistantAccess.ValueKey"/>. Who
    /// logged on last is off to begin with: it tells what a person does, not whose device it is.
    /// </summary>
    public List<string> Off { get; init; } = [AssistantAccess.ValueKey(FieldKeys.LastLoggedOnUser)];
    /// <summary>Local accounts and remote access from the push agent. Off by default: they are sensitive.</summary>
    public bool IncludeAccess { get; init; }
}

/// <summary>
/// The one place that decides which values an assistant gets. The same value can be in several places: reported by the
/// sources, in a TOPdesk field, in Explore under another name, in the text of an alert. Kept back in one of them, it is
/// kept back in all. A TOPdesk field that is switched off for Excel and Power BI is off here too.
/// </summary>
public sealed class AssistantAccess
{
    /// <summary>The MAC addresses of the network adapters, which are no field of their own.</summary>
    public const string MacAddresses = "mac_addresses";

    /// <summary>The key of a TOPdesk field in <see cref="AssistantConfig.Off"/>, the same as in Explore.</summary>
    public static string FieldKey(string topdeskFieldId) => ExploreFields.TopdeskPrefix + topdeskFieldId;
    /// <summary>The key of a value the sources report in <see cref="AssistantConfig.Off"/>.</summary>
    public static string ValueKey(string fieldKey) => "value." + fieldKey;

    /// <summary>The values that come with <see cref="AssistantConfig.IncludeAccess"/>.</summary>
    public static IReadOnlySet<string> AccessValues { get; } = ExploreFields.BuiltIn.Where(f => f.Key.StartsWith(ExploreFields.AccessPrefix, StringComparison.OrdinalIgnoreCase))
        .Select(f => f.Key[ExploreFields.AccessPrefix.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>One value under two names.</summary>
    private static readonly string[][] Same = [[FieldKeys.IpAddress, FieldKeys.PrivateIpAddresses], [FieldKeys.Description, FieldKeys.AllDescriptions], [FieldKeys.OsVersion, FieldKeys.OsBuild, FieldKeys.OsRelease],
        [FieldKeys.Model, FieldKeys.ModelNumber]];

    /// <summary>The values behind the fields TopFeed adds in Explore. One that is kept back takes the field with it.</summary>
    private static readonly Dictionary<string, string[]> Behind = new(StringComparer.OrdinalIgnoreCase)
    {
        [ExploreFields.Os] = [FieldKeys.OsName], [ExploreFields.OsEdition] = [FieldKeys.OsName], [ExploreFields.OsVersion] = [FieldKeys.OsName, FieldKeys.OsVersion],
        [ExploreFields.OsRelease] = [FieldKeys.OsVersion], [ExploreFields.OsBuild] = [FieldKeys.OsVersion],
        [ExploreFields.Manufacturer] = [FieldKeys.Manufacturer], [ExploreFields.Model] = [FieldKeys.Model], [ExploreFields.ModelNumber] = [FieldKeys.ModelNumber],
        [ExploreFields.Encryption] = [FieldKeys.BitLocker, FieldKeys.IsEncrypted], [ExploreFields.EncryptionMethod] = [FieldKeys.BitLocker, FieldKeys.IsEncrypted],
        [ExploreFields.DrivesEncrypted] = [FieldKeys.BitLocker, FieldKeys.IsEncrypted], [ExploreFields.SystemDriveUsed] = [FieldKeys.SystemDriveUsed],
        [ExploreFields.FullestVolume] = [FieldKeys.SystemDriveUsed], [ExploreFields.Drives] = [FieldKeys.DiskTotalGb],
        [ExploreFields.Tpm] = [FieldKeys.Tpm], [ExploreFields.SecureBoot] = [FieldKeys.SecureBoot], [ExploreFields.Compliance] = [FieldKeys.ComplianceState],
        [ExploreFields.BiosPassword] = [FieldKeys.BiosPassword], [ExploreFields.PowerOnPassword] = [FieldKeys.BiosPassword],
        [ExploreFields.WarrantyEnd] = [FieldKeys.WarrantyEnd], [ExploreFields.WarrantyStart] = [FieldKeys.WarrantyStart],
        [ExploreFields.WarrantyName] = [FieldKeys.WarrantyName], [ExploreFields.ShippedOn] = [FieldKeys.ShippedOn], [ExploreFields.Activity] = [FieldKeys.Activity],
    };

    private readonly HashSet<string> _fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _access;

    public AssistantAccess(AssistantConfig config, ReportingConfig feed, TopdeskMappingConfig mapping)
    {
        _access = config.IncludeAccess;
        foreach (var key in config.Off) (key.StartsWith(ValueKey(""), StringComparison.OrdinalIgnoreCase) ? _values : _fields).Add(key[(key.IndexOf('.') + 1)..]);
        _fields.UnionWith(feed.Fields.Where(f => f.Off).Select(f => f.Id));
        if (!_access) _values.UnionWith(AccessValues);
        // A value goes to a field in every template, and a field can take different values in two templates.
        var mapped = mapping.HardwareTemplates.SelectMany(t => t.Fields).Where(f => !string.IsNullOrWhiteSpace(f.TopdeskFieldId)).ToList();
        for (var known = -1; known != _fields.Count + _values.Count;)
        {
            known = _fields.Count + _values.Count;
            foreach (var m in mapped)
            {
                if (_fields.Contains(m.TopdeskFieldId)) _values.Add(m.FieldKey);
                if (_values.Contains(m.FieldKey)) _fields.Add(m.TopdeskFieldId);
            }
            foreach (var same in Same.Where(s => s.Any(_values.Contains))) _values.UnionWith(same);
            // Most names in DNS begin with the hostname.
            if (_values.Contains(FieldKeys.Hostname)) _values.UnionWith([FieldKeys.DnsNames, FieldKeys.DnsAliases]);
        }
    }

    /// <summary>A value the sources report, by its field key.</summary>
    public bool Value(string fieldKey) => !_values.Contains(fieldKey);

    /// <summary>A field of Explore.</summary>
    public bool Field(string exploreKey) =>
        exploreKey.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase) ? !_fields.Contains(exploreKey[ExploreFields.TopdeskPrefix.Length..])
        : exploreKey.StartsWith(ExploreFields.AccessPrefix, StringComparison.OrdinalIgnoreCase) ? _access && Value(exploreKey[ExploreFields.AccessPrefix.Length..])
        : !Behind.TryGetValue(exploreKey, out var values) || values.All(Value);

    /// <summary>The data of Explore with only the fields an assistant may use: the others are unknown to every question.</summary>
    public ExploreSnapshot Of(ExploreSnapshot data) => new()
    {
        Devices = data.Devices, Fields = data.Fields.Where(f => Field(f.Key)).ToList(), TopdeskReadAt = data.TopdeskReadAt, LoadedAt = data.LoadedAt,
    };

    /// <summary>The values a search may look in. The name and ID of the asset always: without them nothing can be talked about.</summary>
    public IReadOnlyList<FoundIn> SearchIn => InventorySearch.DeviceValues
        .Where(v => v is FoundIn.Name or FoundIn.AssetId || (v is FoundIn.Mac ? Value(MacAddresses) : InventorySearch.ByFieldKey.Where(k => k.Value == v).All(k => Value(k.Key)))).ToList();

    /// <summary>
    /// The title of an alert may be told. Some hold values of fields, and some name a record of a source by its hostname or,
    /// without one, by its serial number.
    /// </summary>
    public bool AlertTitle(string type) => type switch
    {
        // It quotes the value of any field, also of one that had a TOPdesk field when the alert was raised and has none now.
        nameof(AlertType.ValueNotWritten) => _fields.Count == 0 && _values.All(v => v == FieldKeys.LastLoggedOnUser || AccessValues.Contains(v)),
        nameof(AlertType.DuplicateSerial) => Value(FieldKeys.Serial),
        nameof(AlertType.AgentErrors) or nameof(AlertType.AgentApprovalPending) => Value(FieldKeys.Hostname),
        nameof(AlertType.UnknownDevice) or nameof(AlertType.MatchConflict) or nameof(AlertType.HostnameUncorroborated) =>
            Value(FieldKeys.Hostname) && Value(FieldKeys.Serial) && Value(FieldKeys.VmName),
        _ => true,
    };

    /// <summary>
    /// The text of an alert may be told: only for alerts whose text is made of statuses, sources and times. The others quote
    /// values, addresses or what a device logged.
    /// </summary>
    public bool AlertDetails(string type) => type switch
    {
        nameof(AlertType.DeviceInactive) or nameof(AlertType.TopdeskOnly) or nameof(AlertType.GhostDevice) or nameof(AlertType.AgentGap) or nameof(AlertType.CertificateExpiry) => true,
        nameof(AlertType.SecurityPostureMismatch) => Value(FieldKeys.BitLocker) && Value(FieldKeys.IsEncrypted),
        _ => false,
    };
}
