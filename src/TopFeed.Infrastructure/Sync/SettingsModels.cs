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
    public const string Fields = "fields";
    public const string Agent = "agent";
    public const string AgentExtensions = "agent_extensions";
    public const string ReverseProxy = "reverse_proxy";
}

/// <summary>Push agent schedule and server addresses (Agent deployment page).</summary>
public sealed record AgentConfig
{
    public const int DefaultReportHours = 4;
    public const int DefaultCheckMinutes = 10;
    public static readonly int[] ReportHourChoices = [1, 2, 4, 8, 12, 24];
    public static readonly int[] CheckMinuteChoices = [10, 15, 30, 60];

    /// <summary>A full report is due when the last one is this old.</summary>
    public int ReportIntervalHours { get; init; } = DefaultReportHours;
    /// <summary>How often the agents ask. They are scheduled every 10 minutes and skip runs until this is due.</summary>
    public int CheckMinutes { get; init; } = DefaultCheckMinutes;
    /// <summary>Agents older than the script on the server update themselves at their next check-in.</summary>
    public bool AutoUpdate { get; init; }
    /// <summary>More addresses under which devices reach TopFeed, for example through a reverse proxy.</summary>
    public List<AgentAddress> Addresses { get; init; } = [];

    public int ReportHours => ReportHourChoices.Contains(ReportIntervalHours) ? ReportIntervalHours : DefaultReportHours;
    public int CheckEvery => CheckMinuteChoices.Contains(CheckMinutes) ? CheckMinutes : DefaultCheckMinutes;
}

/// <param name="Fallback">Agents also try this address when the one they were installed with does not answer.</param>
public sealed record AgentAddress
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Fallback { get; set; } = true;

    /// <summary>https://host[:port][/path] without a trailing slash, or an error text.</summary>
    public static string? Check(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Enter the address.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return "Enter an address that starts with https://.";
        if (!string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment) || !string.IsNullOrEmpty(u.UserInfo)) return "Only scheme, host, port and path are allowed.";
        if (!System.Text.RegularExpressions.Regex.IsMatch(url.Trim(), @"^https?://[A-Za-z0-9.\-:\[\]/_]+$")) return "The address contains characters that are not allowed.";
        return null;
    }

    public static string Clean(string url) => url.Trim().TrimEnd('/');
}

/// <summary>Custom fields and value rules (Fields page).</summary>
public sealed record FieldsConfig
{
    public List<TopFeed.Core.Transformation.CustomField> CustomFields { get; init; } = [];
    public List<TopFeed.Core.Transformation.ValueRule> ValueRules { get; init; } = [];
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
    /// <summary>DNS suffixes removed from the hostname written to TOPdesk (<see cref="MergePolicy.HostnameSuffixes"/>).</summary>
    public List<string> HostnameSuffixes { get; init; } = [];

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
    /// <summary>TopFeed sets hardware assets to in use or inactive by what the sources show. Off by default.</summary>
    public bool SetTopdeskStatus { get; init; }
    /// <summary>Status for an asset in use that the sources show as inactive; one of <see cref="InactiveStatuses"/>.</summary>
    public string StatusForInactive { get; init; } = "";
    /// <summary>Status for an asset TopFeed set inactive that is seen again; one of <see cref="InUseStatuses"/>.</summary>
    public string StatusForInUse { get; init; } = "";

    /// <summary>The statuses to set, or null when the setting is off or a status is not in its list (then nothing is written).</summary>
    public StatusWrites? ToStatusWrites() =>
        SetTopdeskStatus && InactiveStatuses.Contains(StatusForInactive.Trim(), StringComparer.OrdinalIgnoreCase)
                         && InUseStatuses.Contains(StatusForInUse.Trim(), StringComparer.OrdinalIgnoreCase)
                         && !RetiredStatuses.Contains(StatusForInactive.Trim(), StringComparer.OrdinalIgnoreCase)
            ? new StatusWrites(StatusForInactive.Trim(), StatusForInUse.Trim()) : null;

    public RelationTarget RelationTarget { get; init; } = RelationTarget.Host;
    public int PlacementStableHours { get; init; } = 24;

    public List<string> ExtraSoftwareExclusions { get; init; } = [];
    /// <summary>Patterns for publishers whose titles are left out (<see cref="SoftwareRules.PublisherExclusions"/>).</summary>
    public List<string> SoftwarePublisherExclusions { get; init; } = [];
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
        HostnameBlocklist = CompileRegexes(HostnameBlocklist),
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
            HostnameSuffixes = HostnameSuffixes.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList(),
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
            .Concat(CompileRegexes(ExtraSoftwareExclusions)).ToList(),
        PublisherExclusions = CompileRegexes(SoftwarePublisherExclusions),
        Granularity = SoftwareGranularity,
        Aliases = SoftwareAliases,
        PublisherAliases = new SoftwareRules().PublisherAliases.Concat(PublisherAliases)
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase),
    };

    private static readonly TimeSpan UserRegexTimeout = TimeSpan.FromMilliseconds(200);

    private static List<Regex> CompileRegexes(IEnumerable<string> patterns)
    {
        var list = new List<Regex>();
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try { list.Add(new Regex(raw.Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, UserRegexTimeout)); }
            catch (ArgumentException) { }
        }
        return list;
    }
}

/// <summary>
/// A TOPdesk hardware template TopFeed reads and writes. Several templates may share a type, for example "Notebook"
/// and "Desktop" as <see cref="TemplateKind.Computer"/>. The type decides thresholds and server handling; the
/// template decides the fields.
/// </summary>
public sealed record AssetTemplate
{
    /// <summary>Stable key, kept when the template is renamed. Devices and rules refer to it.</summary>
    public string Key { get; init; } = "";
    /// <summary>Name shown in TopFeed.</summary>
    public string Name { get; init; } = "";
    public TemplateKind Kind { get; init; } = TemplateKind.Computer;
    /// <summary>TOPdesk template ID or name.</summary>
    public string Reference { get; init; } = "";
    public List<FieldMapping> Fields { get; init; } = [];
    /// <summary>
    /// Asset-ID of a new asset, for example <c>PC-{serial}</c>: TopFeed values in braces. Empty: TOPdesk's automatic
    /// numbering when the template has it, else the hostname.
    /// </summary>
    public string AssetIdPattern { get; init; } = "";
}

/// <summary>Which template a device belongs in, and why.</summary>
public sealed record TemplateChoice(AssetTemplate? Template, string Reason, bool ByRule);

/// <summary>TOPdesk templates and field mapping (spec 16.1, "TOPdesk mapping" page). Templates are referenced by ID or name.</summary>
public sealed record TopdeskMappingConfig
{
    public List<AssetTemplate> HardwareTemplates { get; init; } = DefaultTemplates();
    /// <summary>TOPdesk template ID or name for software assets. Empty: software is not written.</summary>
    public string SoftwareTemplate { get; init; } = "Software";
    /// <summary>Assignment rules in order. The first rule whose conditions hold decides the template.</summary>
    public List<TemplateRule> TemplateRules { get; init; } = [];

    /// <summary>Up to 0.2: one template per type. Read once by <see cref="Upgraded"/>, never written again.</summary>
    public Dictionary<TemplateKind, string>? Templates { get; init; }
    /// <summary>Up to 0.2: fields per type. See <see cref="Templates"/>.</summary>
    public Dictionary<TemplateKind, List<FieldMapping>>? Fields { get; init; }

    public string IgnoreFieldId { get; init; } = "ignore_dynamic_sync";
    public string SuppressAlertsFieldId { get; init; } = "suppress_alerts_until";
    public string SoftwareProductFieldId { get; init; } = "product";
    public string SoftwareVersionFieldId { get; init; } = "version";
    public string SoftwarePublisherFieldId { get; init; } = "publisher";
    public string SoftwareGridFieldId { get; init; } = "installed_on";
    /// <summary>Grid field on hardware assets that lists the sources a device is in. Empty: the grid is not written.</summary>
    public string SourcesGridFieldId { get; init; } = "";
    /// <summary>Grid field on hardware assets that lists the software installed on the device. Empty: not written.</summary>
    public string InstalledSoftwareGridFieldId { get; init; } = "";
    /// <summary>Grid field on hardware assets that lists the network adapters of the device. Empty: not written.</summary>
    public string NetworkGridFieldId { get; init; } = "";
    public string SoftwareUnusedStatus { get; init; } = "unused";
    /// <summary>
    /// Asset-ID of a new software asset, for example <c>SW-{product} {version}</c> ({product}, {version}, {publisher}).
    /// Empty: TOPdesk's automatic numbering when the template has it, else "product version".
    /// </summary>
    public string SoftwareAssetIdPattern { get; init; } = "";
    /// <summary>Status given back to unused software that is installed again. Empty: TopFeed leaves the status alone.</summary>
    public string SoftwareActiveStatus { get; init; } = "";

    /// <summary>Turns a mapping stored by 0.2 or older (one template per type) into the list of templates.</summary>
    public TopdeskMappingConfig Upgraded()
    {
        if (Templates is null) return this;
        var hardware = new List<AssetTemplate>();
        foreach (var kind in Enum.GetValues<TemplateKind>().Where(k => k != TemplateKind.Software))
        {
            var reference = Templates.GetValueOrDefault(kind);
            if (string.IsNullOrWhiteSpace(reference)) continue;
            hardware.Add(new AssetTemplate
            {
                Key = kind.ToString().ToLowerInvariant(), Name = kind.ToString(), Kind = kind, Reference = reference,
                Fields = Fields?.GetValueOrDefault(kind) ?? [],
            });
        }
        return this with
        {
            HardwareTemplates = hardware,
            SoftwareTemplate = Templates.GetValueOrDefault(TemplateKind.Software) ?? "",
            Templates = null,
            Fields = null,
        };
    }

    public AssetTemplate? Template(string? key) => string.IsNullOrEmpty(key) ? null : HardwareTemplates.FirstOrDefault(t => t.Key == key);

    /// <summary>The first template of a type: used where only the type is known.</summary>
    public AssetTemplate? FirstOfKind(TemplateKind kind) => HardwareTemplates.FirstOrDefault(t => t.Kind == kind);

    /// <summary>The device's template, or the first one of its type when the key is unknown (devices read before 0.3).</summary>
    public AssetTemplate? For(string? key, TemplateKind kind) => Template(key) ?? FirstOfKind(kind);

    /// <summary>TOPdesk field id for a merged field key on a template; falls back to the first Computer template, then the key itself.</summary>
    public string FieldId(string? templateKey, TemplateKind kind, string fieldKey) =>
        (For(templateKey, kind)?.Fields ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? (FirstOfKind(TemplateKind.Computer)?.Fields ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? fieldKey;

    public string FieldId(TemplateKind kind, string fieldKey) => FieldId(null, kind, fieldKey);

    /// <summary>
    /// The template a device belongs in: the first assignment rule that holds, otherwise the first template of the
    /// type TopFeed derives from the data, otherwise the first template.
    /// </summary>
    /// <param name="values">All values of a field (merged value of a device, or the values of all records of an unknown device).</param>
    public TemplateChoice Choose(Func<string, IReadOnlyList<string>> values, Classification cls)
    {
        IReadOnlyList<string> All(string key) => key switch
        {
            RuleFields.Type => [cls.Template.ToString().ToLowerInvariant()],
            FieldKeys.ServerType when cls.Template == TemplateKind.Server && values(key).Count == 0 =>
                [cls.ServerType == ServerType.Virtual ? "virtual" : "bare_metal"],
            _ => values(key),
        };
        if (TemplateRuleEngine.FirstMatch(TemplateRules, All, k => Template(k) is not null) is { } m)
            return new(Template(m.Rule.Template), $"assignment rule {m.Index + 1}", true);
        var t = FirstOfKind(cls.Template) ?? HardwareTemplates.FirstOrDefault();
        return new(t, $"its type, {cls.Template.ToString().ToLowerInvariant()} ({cls.Reason})", false);
    }

    private static List<AssetTemplate> DefaultTemplates()
    {
        static FieldMapping M(string key, string id) => new(key, id);
        List<FieldMapping> common =
        [
            M(FieldKeys.Serial, "serial"), M(FieldKeys.Hostname, "hostname"), M(FieldKeys.Model, "model"), M(FieldKeys.Manufacturer, "manufacturer"),
            M(FieldKeys.OsName, "os"), M(FieldKeys.OsVersion, "os_version"),
        ];
        static AssetTemplate T(TemplateKind kind, List<FieldMapping> fields) =>
            new() { Key = kind.ToString().ToLowerInvariant(), Name = kind.ToString(), Kind = kind, Reference = kind.ToString(), Fields = fields };
        return
        [
            T(TemplateKind.Computer, [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ChassisType, "form_factor"), M(FieldKeys.PrimaryUser, "primary_user")]),
            T(TemplateKind.Server, [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ServerType, "server_type"), M(FieldKeys.ServerRole, "server_role")]),
            T(TemplateKind.Phone, [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")]),
            T(TemplateKind.Tablet, [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")]),
        ];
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
        [AlertType.WrongTemplate] = new() { RecipientGroup = "asset_manager" },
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

/// <summary>
/// Reverse proxies whose X-Forwarded-For/-Proto/-Host headers TopFeed trusts (Certificates page). Added to what the
/// configuration (ForwardedHeaders:*) trusts; takes effect without a restart.
/// </summary>
public sealed record ReverseProxyConfig
{
    public bool Enabled { get; init; }
    /// <summary>IP addresses (10.0.0.5) and networks (10.0.0.0/24) of the proxies.</summary>
    public List<string> Trusted { get; init; } = [];
    /// <summary>
    /// Also trust the networks of the container's own interfaces: a proxy on the Docker host or in the same Docker
    /// network reaches TopFeed from there.
    /// </summary>
    public bool TrustContainerNetworks { get; init; }
}
