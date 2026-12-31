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

    /// <summary>
    /// The value as JSON for a jsonb column. PostgreSQL stores no NUL character there and would refuse everything saved
    /// with it, so NULs are left out: sources pass on file versions and names that contain some.
    /// </summary>
    public static string Write<T>(T value) => WithoutNul(JsonSerializer.Serialize(value, Options));

    private static string WithoutNul(string json) =>
        json.Contains(@"\u0000", StringComparison.Ordinal) ? EscapeRegex.Replace(json, m => m.Value == @"\u0000" ? "" : m.Value) : json;

    // One escape after the other, so that an escaped backslash followed by the text "u0000" is not taken for a NUL.
    private static readonly System.Text.RegularExpressions.Regex EscapeRegex = new(@"\\(?:u[0-9a-fA-F]{4}|.)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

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
    /// <summary>Which addresses may open which part of TopFeed (<see cref="NetworkAccessConfig"/>).</summary>
    public const string NetworkAccess = "network_access";
    public const string Syslog = "syslog";
    public const string Reporting = "reporting";
    /// <summary>Access for AI assistants (<see cref="Assistants.AssistantConfig"/>).</summary>
    public const string Assistants = "assistants";
    /// <summary>The card inside TOPdesk (<see cref="TopdeskCardConfig"/>).</summary>
    public const string TopdeskCard = "topdesk_card";
    /// <summary>Addresses of the manufacturers' support pages (<see cref="SupportLinksConfig"/>).</summary>
    public const string SupportLinks = "support_links";
}

public enum SyslogProtocol { Udp, Tcp, Tls }

/// <summary>Forwarding of audit entries, alerts and errors to a syslog server (RFC 5424). Off by default.</summary>
public sealed record SyslogConfig
{
    /// <summary>local0.</summary>
    public const int DefaultFacility = 16;
    public bool Enabled { get; init; }
    /// <summary>Name or IP address of the syslog server.</summary>
    public string Host { get; init; } = "";
    /// <summary>0: the standard port of the protocol, 514 or 6514 with TLS.</summary>
    public int Port { get; init; }
    public SyslogProtocol Protocol { get; init; } = SyslogProtocol.Udp;
    /// <summary>0 to 23; the facilities local0 to local7 are 16 to 23.</summary>
    public int Facility { get; init; } = DefaultFacility;
    /// <summary>Every entry of the audit log: settings, decisions, sign-ins of the local administrator.</summary>
    public bool SendAudit { get; init; } = true;
    /// <summary>Alerts when they are raised (also again) and when they are resolved.</summary>
    public bool SendAlerts { get; init; } = true;
    /// <summary>Errors from TopFeed's log: failed sync runs, sources and TOPdesk that cannot be reached.</summary>
    public bool SendLogs { get; init; } = true;
    /// <summary>With <see cref="SendLogs"/>: also warnings.</summary>
    public bool LogWarnings { get; init; }
    /// <summary>HOSTNAME of the messages; empty: the name of the machine or container.</summary>
    public string Hostname { get; init; } = "";

    [JsonIgnore]
    public int EffectivePort => Port is > 0 and <= 65535 ? Port : Protocol == SyslogProtocol.Tls ? 6514 : 514;

    /// <summary>Why the settings cannot be saved, or null.</summary>
    public string? Check()
    {
        if (Port is < 0 or > 65535) return "The port must be between 1 and 65535 (or empty for the standard port).";
        if (Facility is < 0 or > 23) return "The facility must be between 0 and 23.";
        if (Host.Length > 253 || Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '@')) return "Enter the name or IP address of the syslog server, without protocol or port.";
        if (Enabled && Host.Trim().Length == 0) return "Enter the syslog server.";
        if (Hostname.Length > 255) return "The server name in the messages may have at most 255 characters.";
        return null;
    }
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
    /// <summary>
    /// TopFeed takes accounts and access from agents whose device allows it (-CollectAccess). Off: the agents do not
    /// collect them, and what one sends anyway is dropped before it is stored.
    /// </summary>
    public bool CollectAccess { get; init; }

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

/// <summary>Custom fields, value rules and names for models (Fields page).</summary>
public sealed record FieldsConfig
{
    public List<TopFeed.Core.Transformation.CustomField> CustomFields { get; init; } = [];
    public List<TopFeed.Core.Transformation.ValueRule> ValueRules { get; init; } = [];
    /// <summary>Names an admin typed for machine types of Lenovo, such as 21D8. They count more than the learned ones (<see cref="ModelNames"/>).</summary>
    public Dictionary<string, string> ModelNames { get; init; } = [];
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
    /// <summary>Version detail of single products, by name; the others have <see cref="SoftwareDefaultGranularity"/>.</summary>
    public Dictionary<string, VersionGranularity> SoftwareGranularity { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public VersionGranularity SoftwareDefaultGranularity { get; init; } = VersionGranularity.Full;
    public Dictionary<string, string> SoftwareAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Extra publisher aliases (raw publisher contains → canonical), added to the built-in ones.</summary>
    public Dictionary<string, string> PublisherAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Titles reported only by push agents are created in TOPdesk once seen on this many devices.</summary>
    public int PushOnlySoftwareMinDevices { get; init; } = 1;
    /// <summary>Days without installations before a software asset gets the status for unused software; 0: at once.</summary>
    public int SoftwareUnusedAfterDays { get; init; } = 0;
    /// <summary>What happens in TOPdesk to a software asset that no device has had for <see cref="SoftwareRemoveAfterDays"/>.</summary>
    public SoftwareRemoval SoftwareRemoval { get; init; } = SoftwareRemoval.Never;
    public int SoftwareRemoveAfterDays { get; init; } = 30;
    /// <summary>The TOPdesk archiving reason for <see cref="SoftwareRemoval.Archive"/>. Empty: the one of the TOPdesk integration, if any.</summary>
    public string SoftwareArchiveReasonId { get; init; } = "";
    /// <summary>
    /// Only assets whose checkbox <see cref="TopdeskMappingConfig.SoftwareRemovalFieldId"/> is ticked are removed. TopFeed
    /// ticks it on the assets it creates; untick it in TOPdesk to keep an asset.
    /// </summary>
    public bool SoftwareRemoveOnlyMarked { get; init; } = true;

    public int UnknownDeviceGraceDays { get; init; } = 3;

    /// <summary>Names for the model numbers of Lenovo. Not stored with the rules: <see cref="SettingsStore.RulesAsync"/> adds them, so that merging and matching have them everywhere.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ModelNameBook ModelNames { get; init; } = ModelNameBook.Empty;

    public MatchSettings ToMatchSettings() => new()
    {
        SerialBlocklist = SerialNormalizer.DefaultBlocklist.Concat(ExtraSerialBlocklist.Select(s => SerialNormalizer.Normalize(s, new HashSet<string>()) ?? s))
            .ToHashSet(StringComparer.Ordinal),
        MacOuiBlocklist = MacAddressNormalizer.DefaultOuiBlocklist.Concat(ExtraMacOuiBlocklist.Select(o => new string(o.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant()))
            .ToHashSet(StringComparer.Ordinal),
        HostnameBlocklist = CompileRegexes(HostnameBlocklist),
        MacStabilityPeriod = TimeSpan.FromDays(MacStabilityDays),
        Hostname = HostnameScoring,
        ModelNames = ModelNames,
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
            ModelNames = ModelNames,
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
        Granularity = GranularityByTitle(),
        DefaultGranularity = SoftwareDefaultGranularity,
        Aliases = SoftwareAliases,
        PublisherAliases = new SoftwareRules().PublisherAliases.Concat(PublisherAliases)
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase),
    };

    /// <summary><see cref="SoftwareGranularity"/> for every spelling of a name the catalog takes for one product.</summary>
    public IReadOnlyDictionary<string, VersionGranularity> GranularityByTitle()
    {
        var byTitle = new Dictionary<string, VersionGranularity>(SoftwareNormalizer.Titles);
        foreach (var (name, g) in SoftwareGranularity) byTitle.TryAdd(name, g);
        return byTitle;
    }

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
/// A TOPdesk hardware template TopFeed reads and writes: the name in TopFeed, the TOPdesk template and its fields.
/// Which devices belong in it is decided by template routing (<see cref="TopdeskMappingConfig.TemplateRules"/>).
/// </summary>
public sealed record AssetTemplate
{
    /// <summary>Stable key, kept when the template is renamed. Devices and rules refer to it.</summary>
    public string Key { get; init; } = "";
    /// <summary>Name shown in TopFeed.</summary>
    public string Name { get; init; } = "";
    /// <summary>TOPdesk template ID or name.</summary>
    public string Reference { get; init; } = "";
    public List<FieldMapping> Fields { get; init; } = [];
    /// <summary>
    /// Asset-ID of a new asset, for example <c>PC-{serial}</c>: TopFeed values in braces. Empty: TOPdesk's automatic
    /// numbering when the template has it, else the hostname.
    /// </summary>
    public string AssetIdPattern { get; init; } = "";
    /// <summary>
    /// Up to 0.12: the device type the template was for, which routed devices without a matching rule. Read once by
    /// <see cref="TopdeskMappingConfig.Upgraded"/>, which turns it into template routing; never written again.
    /// </summary>
    public DeviceType? Kind { get; init; }
}

/// <summary>Which template a device belongs in, and why.</summary>
/// <param name="ByRule">A routing rule decided, not the fallback template.</param>
/// <param name="Flag">An asset in another template raises a "Wrong template" alert.</param>
public sealed record TemplateChoice(AssetTemplate? Template, string Reason, bool ByRule, bool Flag = false);

/// <summary>TOPdesk templates and field mapping (spec 16.1, "TOPdesk mapping" page). Templates are referenced by ID or name.</summary>
public sealed record TopdeskMappingConfig
{
    public List<AssetTemplate> HardwareTemplates { get; init; } = DefaultTemplates();
    /// <summary>Key of the hardware template a device goes in when no routing rule holds.</summary>
    public string FallbackTemplate { get; init; } = "computer";
    /// <summary>TOPdesk template ID or name for software assets. Empty: software is not written.</summary>
    public string SoftwareTemplate { get; init; } = "Software";
    /// <summary>Template routing in order. The first rule whose conditions hold decides the template.</summary>
    public List<TemplateRule> TemplateRules { get; init; } = DefaultRouting();

    /// <summary>Up to 0.2: one template per type. Read once by <see cref="Upgraded"/>, never written again.</summary>
    public Dictionary<string, string>? Templates { get; init; }
    /// <summary>Up to 0.2: fields per type. See <see cref="Templates"/>.</summary>
    public Dictionary<string, List<FieldMapping>>? Fields { get; init; }

    public string IgnoreFieldId { get; init; } = "ignore_dynamic_sync";
    /// <summary>
    /// Field of the hardware assets that holds the status the Rules lists compare with (in use, inactive, retired), and
    /// that TopFeed writes when it sets the status. Empty: TOPdesk's own <c>@status</c>. Up to 0.12.19 this was the
    /// TOPdesk integration's setting <c>statusFieldId</c>; the migration StatusFieldOnMapping moved it here.
    /// </summary>
    public string StatusFieldId { get; init; } = "";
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
    /// <summary>Grid field on hardware assets that lists the drives of the device. Empty: not written.</summary>
    public string DrivesGridFieldId { get; init; } = "";
    /// <summary>Grid field on hardware assets that lists the local accounts of the device (push agent). Empty: not written.</summary>
    public string AccountsGridFieldId { get; init; } = "";
    /// <summary>
    /// Text field on hardware assets for the key of the asset's card (<see cref="TopdeskCardConfig"/>), which the address in
    /// the Web content widget takes. Empty: no key is written.
    /// </summary>
    public string CardKeyFieldId { get; init; } = "";
    /// <summary>The same on software assets.</summary>
    public string SoftwareCardKeyFieldId { get; init; } = "";
    /// <summary>TOPdesk fields that hold a card key: not shown among the values of a device, and in no list or report.</summary>
    [JsonIgnore]
    public IReadOnlySet<string> CardKeyFields => new[] { CardKeyFieldId, SoftwareCardKeyFieldId }.Select(f => f.Trim()).Where(f => f.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    public string SoftwareUnusedStatus { get; init; } = "unused";
    /// <summary>
    /// A checkbox of the software template, for example "Delete if not in use". TopFeed ticks it on the software assets it
    /// creates; with <see cref="RulesConfig.SoftwareRemoveOnlyMarked"/> only ticked assets are removed. Empty: none.
    /// </summary>
    public string SoftwareRemovalFieldId { get; init; } = "";
    /// <summary>
    /// Asset-ID of a new software asset, for example <c>SW-{product} {version}</c> ({product}, {version}, {publisher}).
    /// Empty: TOPdesk's automatic numbering when the template has it, else "product version".
    /// </summary>
    public string SoftwareAssetIdPattern { get; init; } = "";
    /// <summary>
    /// TOPdesk link type that links a software asset to the devices that have it. TopFeed owns every link of this type
    /// on the software assets. Empty: no links.
    /// </summary>
    public string SoftwareLinkTypeId { get; init; } = "";
    /// <summary>Status given back to unused software that is installed again. Empty: TopFeed leaves the status alone.</summary>
    public string SoftwareActiveStatus { get; init; } = "";

    /// <summary>
    /// Turns a mapping stored by an earlier version into the current form. Up to 0.2 it had one template per type; up
    /// to 0.12 every template had a type, and a device without a matching rule went in the first template of its type.
    /// That becomes routing ("Type (TopFeed) is server → Server") after the rules of the user, which flags nothing,
    /// as the type never did; the first computer template becomes the fallback. Where assets go does not change.
    /// </summary>
    public TopdeskMappingConfig Upgraded()
    {
        var m = this;
        if (Templates is not null)
        {
            var hardware = new List<AssetTemplate>();
            foreach (var (name, reference) in Templates)
            {
                if (!Enum.TryParse<DeviceType>(name, true, out var type) || string.IsNullOrWhiteSpace(reference)) continue;
                var key = type.ToString().ToLowerInvariant();
                hardware.Add(new AssetTemplate
                {
                    Key = key, Name = type.ToString(), Kind = type, Reference = reference,
                    Fields = Fields?.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value ?? [],
                });
            }
            m = m with
            {
                HardwareTemplates = [.. hardware.OrderBy(t => t.Kind)],
                SoftwareTemplate = Templates.FirstOrDefault(kv => string.Equals(kv.Key, "Software", StringComparison.OrdinalIgnoreCase)).Value ?? "",
                Templates = null,
                Fields = null,
            };
        }
        if (m.HardwareTemplates.Any(t => t.Kind is not null))
        {
            var typed = m.HardwareTemplates.Select(t => (Template: t, Type: t.Kind ?? DeviceType.Computer)).ToList();
            var fallback = typed.FirstOrDefault(t => t.Type == DeviceType.Computer).Template ?? typed[0].Template;
            var routes = typed.Where(t => t.Type != DeviceType.Computer).GroupBy(t => t.Type).OrderBy(g => g.Key)
                .Select(g => Route(g.Key, g.First().Template.Key));
            // A mapping without stored rules got the default routing when it was read: the same rules, once, and only
            // those to a template that exists.
            var rules = m.TemplateRules.Concat(routes).DistinctBy(Json.Write).Where(r => m.Template(r.Template) is not null).ToList();
            m = m with
            {
                HardwareTemplates = [.. m.HardwareTemplates.Select(t => t with { Kind = null })],
                FallbackTemplate = fallback.Key,
                TemplateRules = rules,
            };
        }
        return m;
    }

    public AssetTemplate? Template(string? key) => string.IsNullOrEmpty(key) ? null : HardwareTemplates.FirstOrDefault(t => t.Key == key);

    /// <summary>The template a device goes in when no routing rule holds; the first template if the chosen one is gone.</summary>
    public AssetTemplate? Fallback() => Template(FallbackTemplate) ?? HardwareTemplates.FirstOrDefault();

    /// <summary>The device's template, or the fallback template when the key is unknown (devices read before 0.3).</summary>
    public AssetTemplate? For(string? key) => Template(key) ?? Fallback();

    /// <summary>
    /// TOPdesk field ID for a merged field key on a template. A template that does not map the field uses the ID of the
    /// fallback template, then the key itself.
    /// </summary>
    public string FieldId(string? templateKey, string fieldKey) =>
        (For(templateKey)?.Fields ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? (Fallback()?.Fields ?? []).FirstOrDefault(m => m.FieldKey == fieldKey)?.TopdeskFieldId
        ?? fieldKey;

    /// <summary>The template a device belongs in: the first routing rule that holds, otherwise the fallback template.</summary>
    /// <param name="values">All values of a field (merged value of a device, or the values of all records of an unknown device).</param>
    /// <param name="cls">What the device is by its data, for "Type (TopFeed)" and a server type no source reports.</param>
    public TemplateChoice Choose(Func<string, IReadOnlyList<string>> values, Classification cls)
    {
        IReadOnlyList<string> All(string key) => key switch
        {
            RuleFields.Type => [cls.Type.ToString().ToLowerInvariant()],
            FieldKeys.ServerType when cls.Type == DeviceType.Server && values(key).Count == 0 =>
                [cls.ServerType == ServerType.Virtual ? "virtual" : "bare_metal"],
            _ => values(key),
        };
        if (TemplateRuleEngine.FirstMatch(TemplateRules, All, k => Template(k) is not null) is { } m)
            return new(Template(m.Rule.Template), $"routing rule {m.Index + 1}", true, m.Rule.Flag);
        return new(Fallback(), "the fallback template (no routing rule holds)", false);
    }

    /// <summary>"Type (TopFeed) is …" to a template, without flagging assets in other templates.</summary>
    public static TemplateRule Route(DeviceType type, string template) => new()
    {
        Template = template, Flag = false,
        Conditions = [new RuleCondition { Field = RuleFields.Type, Operator = ConditionOperator.Is, Value = type.ToString().ToLowerInvariant() }],
    };

    private static List<TemplateRule> DefaultRouting() =>
        [Route(DeviceType.Server, "server"), Route(DeviceType.Phone, "phone"), Route(DeviceType.Tablet, "tablet")];

    private static List<AssetTemplate> DefaultTemplates()
    {
        static FieldMapping M(string key, string id) => new(key, id);
        List<FieldMapping> common =
        [
            M(FieldKeys.Serial, "serial"), M(FieldKeys.Hostname, "hostname"), M(FieldKeys.Model, "model"), M(FieldKeys.Manufacturer, "manufacturer"),
            M(FieldKeys.OsName, "os"), M(FieldKeys.OsVersion, "os_version"),
        ];
        static AssetTemplate T(DeviceType kind, List<FieldMapping> fields) =>
            new() { Key = kind.ToString().ToLowerInvariant(), Name = kind.ToString(), Reference = kind.ToString(), Fields = fields };
        return
        [
            T(DeviceType.Computer, [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ChassisType, "form_factor"), M(FieldKeys.PrimaryUser, "primary_user")]),
            T(DeviceType.Server, [.. common, M(FieldKeys.Cpu, "cpu"), M(FieldKeys.RamMb, "ram_mb"), M(FieldKeys.ServerType, "server_type"), M(FieldKeys.ServerRole, "server_role")]),
            T(DeviceType.Phone, [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")]),
            T(DeviceType.Tablet, [.. common.Where(m => m.FieldKey != FieldKeys.Hostname), M(FieldKeys.PrimaryUser, "primary_user")]),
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
        [AlertType.DuplicateSerial] = new() { RecipientGroup = "asset_manager" },
        [AlertType.ValueNotWritten] = new() { RecipientGroup = "admins" },
        [AlertType.AgentErrors] = new() { RecipientGroup = "admins" },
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

/// <summary>The parts of TopFeed that can be open to different addresses (Network access page).</summary>
public enum AccessArea
{
    /// <summary>The pages and the sign-in, and everything that is no part of its own.</summary>
    Web,
    /// <summary>The card inside TOPdesk.</summary>
    Card,
    /// <summary>Dashboards behind a link.</summary>
    Dashboards,
    /// <summary>The feed for Excel and Power BI.</summary>
    Reporting,
    /// <summary>The MCP server for AI assistants.</summary>
    Assistants,
    /// <summary>Registration, check-in, inventory and scripts of the push agents.</summary>
    Agents,
    /// <summary>Health checks.</summary>
    Monitoring,
}

public enum AccessMode
{
    /// <summary>Whoever may open the web interface.</summary>
    LikeWeb,
    Everyone,
    /// <summary>Only the addresses of the rule.</summary>
    Listed,
    Nobody,
}

/// <summary>Who may open one part of TopFeed.</summary>
public sealed record AccessRule
{
    public AccessMode Mode { get; init; }
    /// <summary>With <see cref="AccessMode.Listed"/>: an IP address or a network each, and after a space a note for people ("10.0.10.0/24 Admins").</summary>
    public List<string> Addresses { get; init; } = [];
}

/// <summary>
/// Which addresses may open which part of TopFeed: what a reverse proxy in front would otherwise decide. Off by default. It
/// comes before sign-in and keys and replaces neither.
/// </summary>
public sealed record NetworkAccessConfig
{
    public bool Enabled { get; init; }
    public Dictionary<AccessArea, AccessRule> Rules { get; init; } = [];

    public AccessRule RuleFor(AccessArea area) => Rules.GetValueOrDefault(area) ?? Default(area);

    /// <summary>Agents and monitoring stay open until an admin decides otherwise: switching the rules on must not cut off the devices.</summary>
    public static AccessRule Default(AccessArea area) => new()
    {
        Mode = area switch
        {
            AccessArea.Web => AccessMode.Listed,
            AccessArea.Agents or AccessArea.Monitoring => AccessMode.Everyone,
            _ => AccessMode.LikeWeb,
        },
    };
}

/// <summary>What TopFeed does with a software asset that no device has any more.</summary>
public enum SoftwareRemoval
{
    /// <summary>The asset stays; it only gets the status for unused software.</summary>
    Never,
    /// <summary>Archived in TOPdesk, and taken out of the archive when a device has the software again.</summary>
    Archive,
    /// <summary>Deleted from TOPdesk; created again when a device has the software again.</summary>
    Delete,
}
