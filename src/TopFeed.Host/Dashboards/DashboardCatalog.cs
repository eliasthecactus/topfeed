using TopFeed.Core.Model;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Reporting;

namespace TopFeed.Host.Dashboards;

/// <summary>A tile that is ready to use, with a sentence about it for the picker.</summary>
public sealed record ReadyTile(string Group, string Help, DashboardTile Tile);

public sealed record DashboardTemplate(string Key, string Name, string Help, IReadOnlyList<string> Tiles);

/// <summary>The tiles and dashboards TopFeed brings along. Everything else is built on the Explore page.</summary>
public static class DashboardCatalog
{
    private const string Devices = "Devices", Security = "Security", Software = "Software", Operations = "Operations";
    public const int NotSeenDays = 30;

    private static ExploreQuery Query(params ExploreFilter[] filters) => ExploreQuery.Default with { Filters = [.. ExploreQuery.Default.Filters, .. filters] };

    private static ReadyTile Bars(string group, string title, string help, params string[] by) =>
        new(group, help, new DashboardTile { Title = title, Kind = DashboardTileKind.Bars, Query = Query() with { GroupBy = [.. by], Display = "chart" } });

    private static ReadyTile Share(string title, string help, string field, params string[] values) =>
        new(Security, help, new DashboardTile { Title = title, Kind = DashboardTileKind.Share, Query = Query() with { GroupBy = [field], Display = "groups" }, Values = [.. values] });

    private static ReadyTile Number(string group, string title, string help, ExploreQuery query, bool rows = false) =>
        new(group, help, new DashboardTile { Title = title, Kind = DashboardTileKind.Number, Width = DashboardWidth.Small, Query = query, CountRows = rows });

    private static ReadyTile Line(string group, string title, string help, string measure, bool total = false) =>
        new(group, help, new DashboardTile { Title = title, Kind = DashboardTileKind.Line, Source = DashboardSource.Trend, Width = DashboardWidth.Wide, Measure = measure, Total = total });

    private static ReadyTile Other(string group, string title, string help, DashboardSource source, DashboardTileKind kind, DashboardWidth width) =>
        new(group, help, new DashboardTile { Title = title, Source = source, Kind = kind, Width = width });

    private static ExploreFilter NotSeen => new(ExploreFields.LastSeen, ExploreOp.OlderThanDays, [NotSeenDays.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    /// <summary>By a key that is only used here and in <see cref="Templates"/>.</summary>
    public static IReadOnlyDictionary<string, ReadyTile> Tiles { get; } = new Dictionary<string, ReadyTile>
    {
        ["devices"] = Number(Devices, "Devices", "Number of TOPdesk assets that are not archived.", Query()),
        ["active"] = new(Devices, "Share of the devices a source has seen lately, as on the Devices page.",
            new DashboardTile { Title = "Active devices", Kind = DashboardTileKind.Share, Width = DashboardWidth.Small, Query = Query() with { GroupBy = [ExploreFields.Activity], Display = "groups" }, Values = ["Active"] }),
        ["not-seen"] = Number(Devices, $"Not seen for {NotSeenDays} days", $"Number of devices no source has seen for {NotSeenDays} days, or ever.", Query(NotSeen)),
        ["os"] = Bars(Devices, "Operating systems", "Devices per operating system.", ExploreFields.Os),
        ["os-version"] = Bars(Devices, "Operating system versions", "Devices per operating system and version.", ExploreFields.OsVersion),
        ["templates"] = Bars(Devices, "TOPdesk templates", "Devices per asset template in TOPdesk.", ExploreFields.Template),
        ["manufacturers"] = Bars(Devices, "Manufacturers", "Devices per manufacturer.", ExploreFields.Manufacturer),
        ["models"] = Bars(Devices, "Models", "Devices per model.", ExploreFields.Model),
        ["activity"] = Bars(Devices, "Activity by template", "Active, inactive and without a source, per TOPdesk template.", ExploreFields.Template, ExploreFields.Activity),
        ["sources"] = Other(Devices, "Reported by", "Devices per source. A device counts for each source that reports it.", DashboardSource.DeviceSources, DashboardTileKind.Bars, DashboardWidth.Medium),
        ["devices-time"] = Line(Devices, "Devices over time", "Number of devices per day.", TrendRecorder.Template, total: true),
        ["os-time"] = Line(Devices, "Operating systems over time", "Devices per operating system and day.", TrendRecorder.OperatingSystem),
        ["templates-time"] = Line(Devices, "TOPdesk templates over time", "Devices per TOPdesk template and day.", TrendRecorder.Template),
        ["activity-time"] = Line(Devices, "Activity over time", "Active, inactive and without a source per day.", TrendRecorder.Activity),
        ["news"] = Other(Devices, "New in the inventory", "How many assets, DNS names, software products, versions and installations are new today, in 7 and in 30 days.", DashboardSource.News, DashboardTileKind.List, DashboardWidth.Medium),
        ["not-seen-list"] = new(Devices, $"Names of the devices no source has seen for {NotSeenDays} days.",
            new DashboardTile { Title = $"Not seen for {NotSeenDays} days", Kind = DashboardTileKind.List, Width = DashboardWidth.Wide, Query = Query(NotSeen) with { Columns = [ExploreFields.LastSeen], Sort = ExploreFields.LastSeen } }),

        ["encryption"] = Share("Drive encryption", "Share of the devices whose system drive is encrypted.", ExploreFields.Encryption, SecurityFacts.On),
        ["bios-password"] = Share("BIOS password", "Share of the devices with a BIOS password, or a certificate in its place. From push agent 1.10 on, for HP, Dell and Lenovo.", ExploreFields.BiosPassword, "Set", "Certificate"),
        ["tpm"] = Share("TPM 2.0", "Share of the devices with a TPM 2.0 that is switched on.", ExploreFields.Tpm, "2.0"),
        ["secure-boot"] = Share("Secure Boot", "Share of the devices that start with Secure Boot.", ExploreFields.SecureBoot, SecurityFacts.On),
        ["compliance"] = Share("Intune compliance", "Share of the devices Intune calls compliant.", ExploreFields.Compliance, "Compliant"),
        ["firewall"] = Share("Firewall", "Share of the devices with the firewall on. From push agents that collect accounts and access.", ExploreFields.AccessPrefix + FieldKeys.FirewallEnabled, "yes"),
        ["encryption-os"] = Bars(Security, "Drive encryption by operating system", "On, off or suspended, per operating system.", ExploreFields.Os, ExploreFields.Encryption),
        ["compliance-os"] = Bars(Security, "Compliance by operating system", "Intune compliance per operating system.", ExploreFields.Os, ExploreFields.Compliance),
        ["encryption-time"] = Line(Security, "Drive encryption over time", "Devices per day by the state of their drive encryption.", TrendRecorder.Encryption),
        ["bios-time"] = Line(Security, "BIOS password over time", "Devices per day with and without a BIOS password.", TrendRecorder.BiosPassword),
        ["compliance-time"] = Line(Security, "Intune compliance over time", "Devices per day by their compliance in Intune.", TrendRecorder.Compliance),
        ["not-encrypted"] = new(Security, "Names of the devices whose system drive is not encrypted.",
            new DashboardTile { Title = "Not encrypted", Kind = DashboardTileKind.List, Width = DashboardWidth.Wide,
                Query = Query(new ExploreFilter(ExploreFields.Encryption, ExploreOp.Is, [SecurityFacts.Off, SecurityFacts.Suspended])) with { Columns = [ExploreFields.Os, ExploreFields.LastSeen] } }),

        ["software-top"] = Bars(Software, "Most installed software", "Devices per product, the most frequent first.", ExploreFields.Product),
        ["publishers"] = Bars(Software, "Publishers", "Devices with software of each publisher.", ExploreFields.Publisher),
        ["software-count"] = Number(Software, "Software versions", "Number of product versions installed on at least one device.", Query() with { View = ExploreView.Software }, rows: true),
        ["software-missing"] = Number(Software, "Software no longer reported", "Installations the newest reports no longer list. TopFeed removes them after some days.",
            Query(new ExploreFilter(ExploreFields.InstallMissing, ExploreOp.NotEmpty, [])) with { View = ExploreView.Installations }, rows: true),
        ["product-versions"] = new(Software, "Devices per version of one product.",
            new DashboardTile { Title = "Versions", Kind = DashboardTileKind.Bars, OneProduct = true, Query = Query() with { GroupBy = [ExploreFields.Version], Display = "chart" } }),
        ["product-time"] = new(Software, "How the versions of one product spread, per week.",
            new DashboardTile { Title = "Versions per week", Kind = DashboardTileKind.Line, Source = DashboardSource.SoftwareTrend, OneProduct = true, Width = DashboardWidth.Wide, Days = 180 }),

        ["alerts"] = Other(Operations, "Open alerts", "Number of open alerts.", DashboardSource.Alerts, DashboardTileKind.Number, DashboardWidth.Small),
        ["alerts-type"] = Other(Operations, "Open alerts by type", "Open alerts per kind.", DashboardSource.Alerts, DashboardTileKind.Bars, DashboardWidth.Medium),
        ["alerts-list"] = Other(Operations, "Newest alerts", "The newest open alerts. Their titles name devices.", DashboardSource.Alerts, DashboardTileKind.List, DashboardWidth.Wide),
        ["alerts-time"] = Line(Operations, "Open alerts over time", "Number of open alerts per day.", TrendRecorder.OpenAlerts, total: true),
        ["integrations"] = Other(Operations, "Connected systems", "State and last sync of every connected system.", DashboardSource.Integrations, DashboardTileKind.List, DashboardWidth.Medium),
        ["not-in-topdesk"] = Other(Operations, "Not in TOPdesk", "Number of machines a source reports that have no asset in TOPdesk.", DashboardSource.NotInTopdesk, DashboardTileKind.Number, DashboardWidth.Small),
        ["last-sync"] = Other(Operations, "Last sync", "When the last sync run ended, and how.", DashboardSource.LastSync, DashboardTileKind.Number, DashboardWidth.Small),
    };

    public static IReadOnlyList<DashboardTemplate> Templates { get; } =
    [
        new("infrastructure", "Infrastructure", "What there is: operating systems, templates, sources and how it develops.",
            ["devices", "active", "not-seen", "last-sync", "os", "os-version", "templates", "sources", "devices-time"]),
        new("security", "Security", "Encryption, BIOS password, TPM, Secure Boot, compliance and firewall, and the devices that are not encrypted.",
            ["encryption", "bios-password", "tpm", "secure-boot", "compliance", "firewall", "encryption-os", "encryption-time", "not-encrypted"]),
        new("software", "Software", "The most installed products, and the versions of one product.",
            ["devices", "software-count", "software-missing", "software-top", "product-versions", "publishers", "product-time"]),
        new("operations", "Operations", "Alerts, connected systems and devices nobody has seen for a while.",
            ["alerts", "not-in-topdesk", "not-seen", "last-sync", "alerts-type", "integrations", "alerts-list", "not-seen-list"]),
        new("empty", "Empty", "No tiles yet.", []),
    ];

    /// <summary>A tile of the catalog for a dashboard, with an ID of its own.</summary>
    public static DashboardTile New(string key) => Tiles[key].Tile with { Id = Guid.CreateVersion7() };

    public static DashboardConfig Config(string template) =>
        new() { Tiles = Templates.First(t => t.Key == template).Tiles.Select(New).ToList() };
}
