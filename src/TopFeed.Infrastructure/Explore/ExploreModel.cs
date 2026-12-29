using TopFeed.Core.Model;
using System.Text.Json.Serialization;

namespace TopFeed.Infrastructure.Explore;

/// <summary>What one row of the result is.</summary>
public enum ExploreView
{
    /// <summary>One row per TOPdesk asset.</summary>
    Devices,
    /// <summary>One row per software product and version, with the number of devices.</summary>
    Software,
    /// <summary>One row per device and installed software version.</summary>
    Installations,
}

/// <summary>How a filter compares.</summary>
public enum ExploreOp
{
    Is, IsNot, Contains, NotContains, StartsWith, Less, LessOrEqual, Greater, GreaterOrEqual, Empty, NotEmpty,
    /// <summary>A date more than N days ago (or no date).</summary>
    OlderThanDays,
    /// <summary>A date within the last N days.</summary>
    WithinDays,
    /// <summary>For "Installed software": the device has one of the products.</summary>
    Includes,
    /// <summary>For "Installed software": the device has none of the products.</summary>
    Excludes,
    /// <summary>A date from today to N days ahead, such as the end of a warranty.</summary>
    InNextDays,
}

public enum ExploreKind { Text, Number, Date, Version, Bool, SoftwareList }

/// <summary>Which comparisons make sense for a kind of field, and what they need.</summary>
public static class ExploreOps
{
    public static IReadOnlyList<ExploreOp> For(ExploreKind kind) => kind switch
    {
        ExploreKind.SoftwareList => [ExploreOp.Includes, ExploreOp.Excludes],
        ExploreKind.Bool => [ExploreOp.Is],
        ExploreKind.Date => [ExploreOp.OlderThanDays, ExploreOp.WithinDays, ExploreOp.InNextDays, ExploreOp.Less, ExploreOp.Greater, ExploreOp.Empty, ExploreOp.NotEmpty],
        ExploreKind.Number or ExploreKind.Version => [ExploreOp.Is, ExploreOp.IsNot, ExploreOp.Less, ExploreOp.LessOrEqual, ExploreOp.Greater, ExploreOp.GreaterOrEqual, ExploreOp.Empty, ExploreOp.NotEmpty],
        _ => [ExploreOp.Is, ExploreOp.IsNot, ExploreOp.Contains, ExploreOp.NotContains, ExploreOp.StartsWith, ExploreOp.Empty, ExploreOp.NotEmpty],
    };

    public static bool NeedsValues(ExploreOp op) => op is not (ExploreOp.Empty or ExploreOp.NotEmpty);
    public static bool CountsDays(ExploreOp op) => op is ExploreOp.OlderThanDays or ExploreOp.WithinDays or ExploreOp.InNextDays;
}

/// <summary>A field is a property of the asset (one value per device) or of an installation (one per installed version).</summary>
public enum ExploreScope { Device, Software }

/// <summary>A field that can be filtered, shown, grouped and sorted.</summary>
/// <param name="TopdeskKind">What TOPdesk itself says a field of a template is (text when it names no type); null while
/// TOPdesk was not asked yet, where <paramref name="Kind"/> is only a guess from the values.</param>
public sealed record ExploreField(string Key, string Name, ExploreScope Scope, ExploreKind Kind, string Group, ExploreKind? TopdeskKind = null);

/// <summary>One filter: all filters must hold; the values of one filter are alternatives.</summary>
public sealed record ExploreFilter(string Field, ExploreOp Op, List<string> Values);

/// <summary>A whole question to the data, as it is kept in the URL and in saved views.</summary>
public sealed record ExploreQuery
{
    public ExploreView View { get; init; } = ExploreView.Devices;
    public List<ExploreFilter> Filters { get; init; } = [];
    /// <summary>Extra columns, by field key, after the default ones of the view.</summary>
    public List<string> Columns { get; init; } = [];
    /// <summary>Up to two fields to group by.</summary>
    public List<string> GroupBy { get; init; } = [];
    public string? Sort { get; init; }
    public bool Descending { get; init; }
    /// <summary>Text that any shown value must contain.</summary>
    public string? Search { get; init; }
    /// <summary>table, groups or chart.</summary>
    public string Display { get; init; } = "table";

    public static ExploreQuery Default => new()
    {
        Filters = [new ExploreFilter(ExploreFields.Archived, ExploreOp.Is, ["no"])],
    };
}

/// <summary>A saved question, shown as a button on the page.</summary>
public sealed record ExploreSavedView(string Name, ExploreQuery Query, string By, DateTimeOffset At);

/// <summary>An installed software version on a device, as in the TOPdesk software lists.</summary>
public sealed record ExploreInstall(string Product, string Version, string? Publisher, string Source, DateTimeOffset? LastSeen, DateTimeOffset? MissingSince = null, Guid VersionId = default);

/// <summary>A TOPdesk asset as TopFeed last read it, with its installed software.</summary>
public sealed class ExploreDevice
{
    public Guid Id { get; init; }
    public string AssetId { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Template { get; init; }
    /// <summary>Key of the template in the mapping, which stays when the template gets another name.</summary>
    public string? TemplateKey { get; init; }
    public string? Status { get; init; }
    public bool Archived { get; init; }
    /// <summary>TOPdesk field values by field ID; dropdown options as their names.</summary>
    public Dictionary<string, string?> Fields { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The values of the date fields before they became text in <see cref="Fields"/>, by field ID.</summary>
    public Dictionary<string, DateTimeOffset> Dates { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? LastSeen { get; init; }
    public string Activity { get; init; } = "";
    public IReadOnlyList<string> Sources { get; init; } = [];
    public IReadOnlyList<ExploreInstall> Installs { get; init; } = [];
    public IReadOnlyList<Core.Model.Drive> Drives { get; init; } = [];
    /// <summary>Operating system, model and security in TopFeed's own words, by field key (<see cref="DeviceFacts"/>); without those nobody reports.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; init; } = new Dictionary<string, string>();
    /// <summary>Accounts and access from the push agent, by the part after <see cref="ExploreFields.AccessPrefix"/>; empty without.</summary>
    public IReadOnlyDictionary<string, string> Access { get; init; } = new Dictionary<string, string>();
}

/// <summary>The data a query runs on: TopFeed's copy of TOPdesk at one moment.</summary>
public sealed class ExploreSnapshot
{
    public IReadOnlyList<ExploreDevice> Devices { get; init; } = [];
    public IReadOnlyList<ExploreField> Fields { get; init; } = [];
    /// <summary>When TopFeed last read TOPdesk.</summary>
    public DateTimeOffset? TopdeskReadAt { get; init; }
    public DateTimeOffset LoadedAt { get; init; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, ExploreField> FieldsByKey => _byKey ??= Fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ExploreField>? _byKey;

    [JsonIgnore]
    public IReadOnlyDictionary<Guid, ExploreDevice> DevicesById => _byId ??= Devices.ToDictionary(d => d.Id);
    private Dictionary<Guid, ExploreDevice>? _byId;
}

/// <summary>The keys of the fields that are not TOPdesk fields of a template.</summary>
public static class ExploreFields
{
    public const string AssetId = "asset.name";
    public const string Template = "asset.template";
    public const string Status = "asset.status";
    public const string Archived = "asset.archived";
    public const string InstalledSoftware = "asset.software";
    public const string SoftwareCount = "asset.softwareCount";
    public const string Product = "sw.product";
    public const string Version = "sw.version";
    public const string Publisher = "sw.publisher";
    public const string InstallSource = "sw.source";
    public const string InstallSeen = "sw.lastSeen";
    /// <summary>"Installed", or "No longer reported" while the software waits to be removed.</summary>
    public const string InstallState = "sw.status";
    public const string InstallMissing = "sw.missingSince";
    public const string LastSeen = "tf.lastSeen";
    public const string Sources = "tf.sources";
    public const string Activity = "tf.activity";
    public const string Drives = "tf.drives";
    public const string DriveCount = "tf.driveCount";
    /// <summary>How full the fullest volume of the device is, in percent.</summary>
    public const string FullestVolume = "tf.fullestVolume";
    /// <summary>How full the drive with the operating system is, in percent. The exact value, not the step TOPdesk gets.</summary>
    public const string SystemDriveUsed = "tf.systemDriveUsed";
    public const string DrivesEncrypted = "tf.drivesEncrypted";
    // What TopFeed merged from the sources, whether or not TOPdesk has a field for it.
    /// <summary>The system without its edition ("Windows 11"), and with what tells its versions apart ("Windows 11 24H2", "macOS 14.5").</summary>
    public const string Os = "tf.os", OsVersion = "tf.osVersion";
    /// <summary>"Enterprise", "24H2", and the version with its patch level ("26100.2605").</summary>
    public const string OsEdition = "tf.osEdition", OsRelease = "tf.osRelease", OsBuild = "tf.osBuild";
    public const string Manufacturer = "tf.manufacturer", Model = "tf.model", ModelNumber = "tf.modelNumber";
    /// <summary>Encryption of the drive with the operating system: On, Off, or Suspended or not finished.</summary>
    public const string Encryption = "tf.encryption";
    public const string EncryptionMethod = "tf.encryptionMethod";
    public const string Tpm = "tf.tpm", SecureBoot = "tf.secureBoot", Compliance = "tf.compliance", BiosPassword = "tf.biosPassword", PowerOnPassword = "tf.powerOnPassword";
    /// <summary>Warranty of Lenovo devices: when it ends and began, the service that ends last, and when the device was delivered.</summary>
    public const string WarrantyEnd = "tf.warrantyEnd", WarrantyStart = "tf.warrantyStart", WarrantyName = "tf.warrantyName", ShippedOn = "tf.shippedOn";
    /// <summary>The fields above: they are the same values as TOPdesk fields can have, but not in the tables of the feed.</summary>
    public static readonly IReadOnlySet<string> Facts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Os, OsVersion, OsEdition, OsRelease, OsBuild, Manufacturer, Model, ModelNumber, Encryption, EncryptionMethod, Tpm, SecureBoot, Compliance, BiosPassword, PowerOnPassword,
        WarrantyEnd, WarrantyStart, WarrantyName, ShippedOn,
    };
    /// <summary>Prefix of the accounts and access values: "tf.access." and the field key (rdp_enabled ...), or "accountNames".</summary>
    public const string AccessPrefix = "tf.access.";
    public const string AccessAccountNames = "accountNames";
    /// <summary>Prefix of a TOPdesk field of a template: "td." and the field ID.</summary>
    public const string TopdeskPrefix = "td.";
    /// <summary>The number of devices of a row of the Software view.</summary>
    public const string Devices = "sw.devices";

    /// <summary>The activity of a device in the words of the Devices page, not as it is stored.</summary>
    public static string? ActivityText(string? state) => state switch { "active" => "Active", "inactive" => "Inactive", "orphan" => "No source", _ => state };

    public static IReadOnlyList<ExploreField> BuiltIn { get; } =
    [
        new(AssetId, "Asset-ID", ExploreScope.Device, ExploreKind.Text, "TOPdesk"),
        new(Template, "Template", ExploreScope.Device, ExploreKind.Text, "TOPdesk"),
        new(Status, "Status", ExploreScope.Device, ExploreKind.Text, "TOPdesk"),
        new(Archived, "Archived", ExploreScope.Device, ExploreKind.Bool, "TOPdesk"),
        new(InstalledSoftware, "Installed software", ExploreScope.Device, ExploreKind.SoftwareList, "Software"),
        new(SoftwareCount, "Number of installed versions", ExploreScope.Device, ExploreKind.Number, "Software"),
        new(Product, "Product", ExploreScope.Software, ExploreKind.Text, "Software"),
        new(Version, "Version", ExploreScope.Software, ExploreKind.Version, "Software"),
        new(Publisher, "Publisher", ExploreScope.Software, ExploreKind.Text, "Software"),
        new(InstallSource, "Reported by", ExploreScope.Software, ExploreKind.Text, "Software"),
        new(InstallSeen, "Installation last reported", ExploreScope.Software, ExploreKind.Date, "Software"),
        new(InstallState, "Installation status", ExploreScope.Software, ExploreKind.Text, "Software"),
        new(InstallMissing, "Not reported since", ExploreScope.Software, ExploreKind.Date, "Software"),
        new(LastSeen, "Last seen (TopFeed)", ExploreScope.Device, ExploreKind.Date, "TopFeed"),
        new(Sources, "Sources (TopFeed)", ExploreScope.Device, ExploreKind.Text, "TopFeed"),
        new(Activity, "Activity (TopFeed)", ExploreScope.Device, ExploreKind.Text, "TopFeed"),
        new(Drives, "Drives", ExploreScope.Device, ExploreKind.Text, "Drives"),
        new(DriveCount, "Number of drives", ExploreScope.Device, ExploreKind.Number, "Drives"),
        new(FullestVolume, "Fullest volume (% used)", ExploreScope.Device, ExploreKind.Number, "Drives"),
        new(SystemDriveUsed, "System drive (% used)", ExploreScope.Device, ExploreKind.Number, "Drives"),
        new(DrivesEncrypted, "Drives encrypted", ExploreScope.Device, ExploreKind.Text, "Drives"),
        new(Os, "Operating system (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(OsVersion, "Operating system version (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(OsEdition, "Operating system edition (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(OsRelease, "Windows release (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(OsBuild, "Operating system build (TopFeed)", ExploreScope.Device, ExploreKind.Version, "System"),
        new(Manufacturer, "Manufacturer (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(Model, "Model (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(ModelNumber, "Model number (TopFeed)", ExploreScope.Device, ExploreKind.Text, "System"),
        new(Encryption, "Drive encryption", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(EncryptionMethod, "Encryption method", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(Tpm, "TPM", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(SecureBoot, "Secure Boot", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(BiosPassword, "BIOS password", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(PowerOnPassword, "Power-on password", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(Compliance, "Intune compliance", ExploreScope.Device, ExploreKind.Text, "Security"),
        new(WarrantyEnd, "Warranty end (TopFeed)", ExploreScope.Device, ExploreKind.Date, "Warranty"),
        new(WarrantyStart, "Warranty start (TopFeed)", ExploreScope.Device, ExploreKind.Date, "Warranty"),
        new(WarrantyName, "Warranty service (TopFeed)", ExploreScope.Device, ExploreKind.Text, "Warranty"),
        new(ShippedOn, "Shipped on (TopFeed)", ExploreScope.Device, ExploreKind.Date, "Warranty"),
        .. Access(),
    ];

    /// <summary>The accounts and access values of the push agent (AccessReport.Fields), and the names of the local accounts.</summary>
    private static IEnumerable<ExploreField> Access()
    {
        (string Key, string Name, ExploreKind Kind)[] fields =
        [
            (FieldKeys.RdpEnabled, "Remote Desktop on", ExploreKind.Bool), (FieldKeys.RdpNla, "Remote Desktop with NLA", ExploreKind.Bool),
            (FieldKeys.RdpPort, "Remote Desktop port", ExploreKind.Number), (FieldKeys.SshServer, "SSH server on", ExploreKind.Bool),
            (FieldKeys.SshPasswordLogin, "SSH accepts passwords", ExploreKind.Bool), (FieldKeys.SshRootLogin, "SSH root login", ExploreKind.Text),
            (FieldKeys.SshPort, "SSH port", ExploreKind.Number), (FieldKeys.WinrmEnabled, "WinRM on", ExploreKind.Bool),
            (FieldKeys.FirewallEnabled, "Firewall on", ExploreKind.Bool), (FieldKeys.ScreenSharing, "Screen Sharing on", ExploreKind.Bool),
            (FieldKeys.RemoteManagement, "Remote Management on", ExploreKind.Bool), (FieldKeys.LocalAccounts, "Local accounts that can log on", ExploreKind.Number),
            (FieldKeys.LocalAdmins, "Local administrators", ExploreKind.Text), (FieldKeys.SshKeys, "SSH keys", ExploreKind.Number),
            (AccessAccountNames, "Local account names", ExploreKind.Text),
        ];
        return fields.Select(f => new ExploreField(AccessPrefix + f.Key, f.Name, ExploreScope.Device, f.Kind, "Accounts and access"));
    }

    public static bool IsSoftware(string key) => key.StartsWith("sw.", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The saved views, stored as one setting.</summary>
public sealed class ExploreSavedViews
{
    public const string Setting = "explore_views";
    public List<ExploreSavedView> Views { get; set; } = [];
}
