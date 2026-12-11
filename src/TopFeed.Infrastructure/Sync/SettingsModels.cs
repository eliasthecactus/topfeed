using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TopFeed.Core.Alerts;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Core.Relations;
using TopFeed.Core.Software;

namespace TopFeed.Infrastructure.Sync;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
    public static T? TryRead<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, Options); } catch (JsonException) { return null; }
    }
}

/// <summary>Setting keys in the settings table.</summary>
public static class SettingKeys
{
    public const string DryRun = "dry_run";
    public const string Rules = "rules";
    public const string TopdeskMapping = "topdesk_mapping";
    public const string Notifications = "notifications";
}

/// <summary>Dry-run configuration as stored (spec 18).</summary>
public sealed record DryRunConfig
{
    public bool Global { get; init; } = true;
    public List<WriteKind> Kinds { get; init; } = [];

    public DryRunSettings ToSettings(IEnumerable<string> dryIntegrations) => new()
    {
        Global = Global,
        Kinds = Kinds.ToHashSet(),
        Integrations = dryIntegrations.ToHashSet(),
    };
}

/// <summary>All matching, mastering, inactivity and software rules, editable on the "Rules" page.</summary>
public sealed record RulesConfig
{
    public List<string> ExtraSerialBlocklist { get; init; } = [];
    public List<string> ExtraMacOuiBlocklist { get; init; } = [];
    public List<string> HostnameBlocklist { get; init; } = HostnameNormalizer.DefaultBlocklist.Select(r => r.ToString()).ToList();
    public int MacStabilityDays { get; init; } = 14;
    public HostnameScoring HostnameScoring { get; init; } = new();

    public Dictionary<string, List<SourceKind>> FieldPriorities { get; init; } =
        new MergePolicy().Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Priority.ToList());
    public Dictionary<string, MasteringMode> FieldModes { get; init; } =
        new MergePolicy().Fields.Where(kv => kv.Value.Mode != MasteringMode.Priority).ToDictionary(kv => kv.Key, kv => kv.Value.Mode);
    public List<SourceKind> DefaultPriority { get; init; } = MergePolicy.DefaultPriority.ToList();
    public Dictionary<SourceKind, int> SourceTimeoutDays { get; init; } =
        new MergePolicy().Timeouts.ToDictionary(kv => kv.Key, kv => (int)kv.Value.TotalDays);

    public int InactiveComputerDays { get; init; } = 60;
    public int InactiveMobileDays { get; init; } = 45;
    public int InactiveBareMetalServerDays { get; init; } = 7;
    public int InactiveVirtualServerDays { get; init; } = 30;
    public int TopdeskOnlyDays { get; init; } = 30;
    public List<string> InUseStatuses { get; init; } = new InactivitySettings().InUseStatuses.ToList();
    public List<string> InactiveStatuses { get; init; } = new InactivitySettings().InactiveStatuses.ToList();
    public List<string> RetiredStatuses { get; init; } = new InactivitySettings().RetiredStatuses.ToList();

    public RelationTarget RelationTarget { get; init; } = RelationTarget.Host;
    public int PlacementStableHours { get; init; } = 24;

    public List<string> ExtraSoftwareExclusions { get; init; } = [];
    public Dictionary<string, VersionGranularity> SoftwareGranularity { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SoftwareAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Extra publisher aliases (raw publisher contains → canonical), added to the built-in ones.</summary>
    public Dictionary<string, string> PublisherAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Titles reported only by push agents are created in TOPdesk once seen on this many devices.</summary>
    public int PushOnlySoftwareMinDevices { get; init; } = 2;
    public int SoftwareUnusedAfterDays { get; init; } = 90;

    public int UnknownDeviceGraceDays { get; init; } = 3;

    public MatchSettings ToMatchSettings() => new()
    {
        SerialBlocklist = SerialNormalizer.DefaultBlocklist.Concat(ExtraSerialBlocklist.Select(s => SerialNormalizer.Normalize(s, new HashSet<string>()) ?? s))
            .ToHashSet(StringComparer.Ordinal),
        MacOuiBlocklist = MacAddressNormalizer.DefaultOuiBlocklist.Concat(ExtraMacOuiBlocklist.Select(o => new string(o.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant()))
            .ToHashSet(StringComparer.Ordinal),
        HostnameBlocklist = HostnameBlocklist.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList(),
        MacStabilityPeriod = TimeSpan.FromDays(MacStabilityDays),
        Hostname = HostnameScoring,
    };

    public MergePolicy ToMergePolicy()
    {
        var keys = FieldPriorities.Keys.Concat(FieldModes.Keys).Distinct();
        return new MergePolicy
        {
            Default = DefaultPriority,
            Fields = keys.ToDictionary(k => k, k => new FieldPolicy(
                FieldPriorities.TryGetValue(k, out var p) ? p : DefaultPriority,
                FieldModes.TryGetValue(k, out var m) ? m : MasteringMode.Priority)),
            Timeouts = SourceTimeoutDays.ToDictionary(kv => kv.Key, kv => TimeSpan.FromDays(kv.Value)),
        };
    }

    public InactivitySettings ToInactivity() => new()
    {
        Computer = TimeSpan.FromDays(InactiveComputerDays),
        Mobile = TimeSpan.FromDays(InactiveMobileDays),
        BareMetalServer = TimeSpan.FromDays(InactiveBareMetalServerDays),
        VirtualServer = TimeSpan.FromDays(InactiveVirtualServerDays),
        TopdeskOnlyAfter = TimeSpan.FromDays(TopdeskOnlyDays),
        InUseStatuses = InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase),
        InactiveStatuses = InactiveStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase),
        RetiredStatuses = RetiredStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase),
    };

    public SoftwareRules ToSoftwareRules() => new()
    {
        Exclusions = SoftwareRules.DefaultExclusions
            .Concat(ExtraSoftwareExclusions.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))).ToList(),
        Granularity = SoftwareGranularity,
        Aliases = SoftwareAliases,
        PublisherAliases = new SoftwareRules().PublisherAliases.Concat(PublisherAliases)
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>TOPdesk templates and field mapping (spec 16.1, "TOPdesk mapping" page). Templates are referenced by ID or name.</summary>
public sealed record TopdeskMappingConfig
{
    public Dictionary<TemplateKind, string> Templates { get; init; } = new()
    {
        [TemplateKind.Computer] = "Computer",
        [TemplateKind.Server] = "Server",
        [TemplateKind.Phone] = "Phone",
        [TemplateKind.Tablet] = "Tablet",
        [TemplateKind.Software] = "Software",
    };

    public Dictionary<TemplateKind, List<FieldMapping>> Fields { get; init; } = DefaultFields();

    public string IgnoreFieldId { get; init; } = "ignore_dynamic_sync";
    public string SuppressAlertsFieldId { get; init; } = "suppress_alerts_until";
    public string SoftwareProductFieldId { get; init; } = "product";
    public string SoftwareVersionFieldId { get; init; } = "version";
    public string SoftwarePublisherFieldId { get; init; } = "publisher";
    public string SoftwareGridFieldId { get; init; } = "installed_on";
    /// <summary>Grid field on hardware assets that lists the sources a device is in. Empty: the grid is not written.</summary>
    public string SourcesGridFieldId { get; init; } = "";
    public string SoftwareUnusedStatus { get; init; } = "unused";

    /// <summary>TOPdesk field id for a merged field key on a template; falls back to the Computer template, then the key itself.</summary>
    public string FieldId(TemplateKind kind, string fieldKey) =>
        (Fields.GetValueOrDefault(kind) ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? (Fields.GetValueOrDefault(TemplateKind.Computer) ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? fieldKey;

    private static Dictionary<TemplateKind, List<FieldMapping>> DefaultFields()
    {
        static FieldMapping M(string key, string id) => new(key, id);
        List<FieldMapping> common =
        [
            M(FieldKeys.Serial, "serial"), M(FieldKeys.Hostname, "hostname"), M(FieldKeys.Model, "model"), M(FieldKeys.Manufacturer, "manufacturer"),
            M(FieldKeys.OsName, "os"), M(FieldKeys.OsVersion, "os_version"),
        ];
        return new()
        {
            [TemplateKind.Computer] = [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ChassisType, "form_factor"), M(FieldKeys.PrimaryUser, "primary_user")],
            [TemplateKind.Server] = [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ServerType, "server_type"), M(FieldKeys.ServerRole, "server_role")],
            [TemplateKind.Phone] = [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")],
            [TemplateKind.Tablet] = [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")],
        };
    }
}

public sealed record AlertTypeConfig
{
    public bool Enabled { get; init; } = true;
    public AlertChannel Channel { get; init; } = AlertChannel.Email;
    public string RecipientGroup { get; init; } = "support";
    public bool Digest { get; init; } = true;
}

public sealed record NotificationConfig
{
    public Dictionary<AlertType, AlertTypeConfig> Types { get; init; } = new()
    {
        [AlertType.UnknownDevice] = new() { RecipientGroup = "support" },
        [AlertType.MatchConflict] = new() { RecipientGroup = "support", Digest = false },
        [AlertType.HardwareChange] = new() { RecipientGroup = "support" },
        [AlertType.HostnameUncorroborated] = new() { RecipientGroup = "asset_manager" },
        [AlertType.DeviceInactive] = new() { RecipientGroup = "asset_manager" },
        [AlertType.TopdeskOnly] = new() { RecipientGroup = "asset_manager" },
        [AlertType.GhostDevice] = new() { RecipientGroup = "security" },
        [AlertType.AgentGap] = new() { RecipientGroup = "security", Enabled = false },
        [AlertType.SecurityPostureMismatch] = new() { RecipientGroup = "security" },
        [AlertType.SyncFailure] = new() { RecipientGroup = "admins", Digest = false },
        [AlertType.Anomaly] = new() { RecipientGroup = "admins", Digest = false },
        [AlertType.ManualChangeConflict] = new() { RecipientGroup = "asset_manager", Enabled = false },
        [AlertType.AgentApprovalPending] = new() { RecipientGroup = "admins", Digest = false },
        [AlertType.CertificateExpiry] = new() { RecipientGroup = "admins", Digest = false },
    };

    public Dictionary<string, List<string>> RecipientGroups { get; init; } = new()
    {
        ["support"] = [], ["asset_manager"] = [], ["security"] = [], ["admins"] = [],
    };

    public string SmtpHost { get; init; } = "";
    public int SmtpPort { get; init; } = 587;
    public bool SmtpStartTls { get; init; } = true;
    public string? SmtpUsername { get; init; }
    /// <summary>Protected with Data Protection; never returned to the browser.</summary>
    public string? SmtpPasswordProtected { get; init; }
    public string SmtpFrom { get; init; } = "topfeed@example.ch";
    public int DigestHourLocal { get; init; } = 7;
    public string? IncidentCategory { get; init; }
    public string? IncidentOperatorGroup { get; init; }
    /// <summary>E-mail address of the TOPdesk person used as caller of incidents. Empty: TOPdesk's dynamic name "TopFeed".</summary>
    public string? IncidentCallerEmail { get; init; }

    private static readonly NotificationConfig Defaults = new();

    /// <summary>
    /// The settings of an alert type. A type missing from a saved configuration (added in a later version) uses its
    /// built-in default, everywhere: the Notifications page, alert evaluation and sending.
    /// </summary>
    public AlertTypeConfig TypeConfig(AlertType type) =>
        Types.TryGetValue(type, out var c) ? c : Defaults.Types.GetValueOrDefault(type) ?? new AlertTypeConfig();
}

/// <summary>
/// Local time of the installation: the TZ variable of the container (default Europe/Zurich). Used for the digest hour
/// and for "mute until" dates.
/// </summary>
public static class LocalTime
{
    public static TimeZoneInfo Zone { get; } = Find(Environment.GetEnvironmentVariable("TZ"));

    public static DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Zone).DateTime);

    /// <summary>
    /// A date field from TOPdesk. TOPdesk sends dates as a timestamp ("2026-12-25T00:00:00.000+0100", or local midnight
    /// in UTC), so it is converted to local time before the date is taken; a plain "yyyy-MM-dd" is used as it is.
    /// </summary>
    public static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (v.Contains('T') && DateTimeOffset.TryParse(v, inv, System.Globalization.DateTimeStyles.AssumeUniversal, out var ts))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ts, Zone).DateTime);
        return v.Length >= 10 && DateOnly.TryParseExact(v[..10], "yyyy-MM-dd", inv, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }

    private static TimeZoneInfo Find(string? id)
    {
        foreach (var candidate in new[] { id, "Europe/Zurich" })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }
}
