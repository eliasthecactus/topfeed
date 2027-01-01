using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using TopFeed.Host.Components.Shared;
using TopFeed.Host.Explore;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Dashboards;

/// <summary>
/// The dashboards and their content. The answers are kept for a minute, so ten screens with the same dashboard cost as
/// much as one.
/// </summary>
public sealed class DashboardService(IDbContextFactory<TopFeedDbContext> dbFactory, ExploreService explore, SettingsStore settings, IConfiguration configuration)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset UpdatedAt, DateTimeOffset At, ExploreSnapshot Data, DashboardView View)> _kept = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    // ---------- Stored dashboards ----------

    public async Task<List<Dashboard>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await db.Dashboards.AsNoTracking().ToListAsync(ct)).Select(Read).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<Dashboard?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct) is { } d ? Read(d) : null;
    }

    private static Dashboard Read(DashboardEntity d) => new(d.Id, d.Name, Json.TryRead<DashboardConfig>(d.ConfigJson) ?? new DashboardConfig(), d.UpdatedAt, d.UpdatedBy);

    public async Task<Guid> CreateAsync(string name, DashboardConfig config, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var d = new DashboardEntity { Id = Guid.CreateVersion7(), Name = name.Trim(), ConfigJson = Json.Write(config), CreatedAt = now, UpdatedAt = now, UpdatedBy = user };
        db.Dashboards.Add(d);
        Audit(db, d.Name, null, $"created ({Tiles(config)})", user);
        await db.SaveChangesAsync(ct);
        return d.Id;
    }

    /// <summary>
    /// Changes the dashboard as it is stored now, so two admins who add tiles at the same time both keep theirs.
    /// </summary>
    public async Task ChangeAsync(Guid id, Func<Dashboard, Dashboard> change, string what, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Dashboards.FromSql($"select * from dashboards where id = {id} for update").FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("This dashboard was deleted in the meantime.");
        var before = Read(d);
        var after = change(before);
        d.Name = after.Name.Trim();
        d.ConfigJson = Json.Write(after.Config);
        d.UpdatedAt = DateTimeOffset.UtcNow;
        d.UpdatedBy = user;
        Audit(db, d.Name, before.Name == d.Name ? Tiles(before.Config) : $"{before.Name}, {Tiles(before.Config)}", $"{what} ({Tiles(after.Config)})", user);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteAsync(Guid id, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Dashboards.FindAsync([id], ct) is not { } d) return;
        db.Dashboards.Remove(d);
        Audit(db, d.Name, Tiles(Read(d).Config), "deleted", user);
        await db.SaveChangesAsync(ct);
        _kept.TryRemove(id, out _);
    }

    private static string Tiles(DashboardConfig c) => c.Tiles.Count == 1 ? "1 tile" : $"{c.Tiles.Count} tiles";

    private static void Audit(TopFeedDbContext db, string name, string? before, string after, string user) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "dashboard", Key = name, OldValue = before, NewValue = after });

    // ---------- Content ----------

    /// <param name="fresh">For the page an admin edits: not up to a minute old.</param>
    public async Task<DashboardView> ViewAsync(Dashboard dashboard, bool fresh = false, CancellationToken ct = default)
    {
        var data = await explore.GetAsync(ct: ct);
        if (!fresh && Kept(dashboard, data) is { } kept) return kept;
        await _gate.WaitAsync(ct);
        try
        {
            if (!fresh && Kept(dashboard, data) is { } again) return again;
            var view = await BuildAsync(dashboard, data, DateTimeOffset.UtcNow, ct);
            _kept[dashboard.Id] = (dashboard.UpdatedAt, DateTimeOffset.UtcNow, data, view);
            return view;
        }
        finally { _gate.Release(); }
    }

    private DashboardView? Kept(Dashboard d, ExploreSnapshot data) =>
        _kept.TryGetValue(d.Id, out var k) && k.UpdatedAt == d.UpdatedAt && ReferenceEquals(k.Data, data) && DateTimeOffset.UtcNow - k.At < MaxAge ? k.View : null;

    private async Task<DashboardView> BuildAsync(Dashboard dashboard, ExploreSnapshot data, DateTimeOffset now, CancellationToken ct)
    {
        var templates = dashboard.Config.Templates;
        var chosen = templates.Count == 0 ? data : new ExploreSnapshot
        {
            Devices = data.Devices.Where(d => d.TemplateKey is { } key && templates.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList(),
            Fields = data.Fields, LoadedAt = data.LoadedAt, TopdeskReadAt = data.TopdeskReadAt,
        };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tiles = new List<(DashboardTile, TileData)>();
        foreach (var tile in dashboard.Config.Tiles) tiles.Add((tile, await AnswerAsync(db, tile, chosen, data, templates, now, ct)));
        var synced = await db.SyncRuns.AsNoTracking().Where(r => r.FinishedAt != null).MaxAsync(r => r.FinishedAt, ct);
        return new DashboardView(dashboard.Id, dashboard.Name, tiles, synced);
    }

    /// <param name="data">The devices the dashboard is about.</param>
    /// <param name="all">All devices: colours are given by it, so they are the same on every dashboard.</param>
    private async Task<TileData> AnswerAsync(TopFeedDbContext db, DashboardTile tile, ExploreSnapshot data, ExploreSnapshot all, List<string> templates, DateTimeOffset now, CancellationToken ct) => tile.Source switch
    {
        DashboardSource.Explore => TileAnswers.Explore(tile, data, all, now),
        DashboardSource.DeviceSources => TileAnswers.DeviceSources(data),
        DashboardSource.Trend => await TrendAsync(db, tile, templates, now, ct),
        DashboardSource.SoftwareTrend => await SoftwareTrendAsync(db, tile, data, templates, now, ct),
        DashboardSource.Alerts => await AlertsAsync(db, tile, templates, ct),
        DashboardSource.Integrations => await IntegrationsAsync(db, now, ct),
        DashboardSource.NotInTopdesk => new NumberData(Fmt.Number(await db.UnknownClusters.CountAsync(c => !c.Resolved, ct)), "Reported by a source, without an asset"),
        DashboardSource.LastSync => await LastSyncAsync(db, ct),
        DashboardSource.News => await NewsAsync(db, templates, now, ct),
        _ => new ProblemData("This tile is from a newer version of TopFeed."),
    };

    private async Task<TileData> TrendAsync(TopFeedDbContext db, DashboardTile tile, List<string> templates, DateTimeOffset now, CancellationToken ct)
    {
        var measure = tile.Measure ?? "";
        // Alerts are not counted per template.
        var perTemplate = templates.Count > 0 && measure != TrendRecorder.OpenAlerts;
        var from = TrendRecorder.DayOf(now).AddDays(-tile.Days);
        var keys = perTemplate ? templates : [""];
        var rows = await db.TrendCounts.AsNoTracking().Where(t => t.Measure == measure && t.Day >= from && keys.Contains(t.Template))
            .GroupBy(t => new { t.Day, t.Value }).Select(g => new { g.Key.Day, g.Key.Value, Count = g.Sum(t => t.Count) }).ToListAsync(ct);
        string Name(string value) => value.Length == 0 ? TileAnswers.NotReported
            : measure == TrendRecorder.OpenAlerts ? Display.AlertType(value) : measure == TrendRecorder.Source ? Display.Source(value)
            : measure == TrendRecorder.Activity ? ExploreFields.ActivityText(value)! : value;
        var unit = measure == TrendRecorder.OpenAlerts ? "alerts" : "devices";
        var counts = rows.Select(r => (r.Day, Name: tile.Total ? char.ToUpperInvariant(unit[0]) + unit[1..] : Name(r.Value), r.Count));
        return TileAnswers.Lines(counts, unit, templates.Count > 0 && !perTemplate ? "All TOPdesk templates" : null, perWeek: false);
    }

    private static async Task<TileData> SoftwareTrendAsync(TopFeedDbContext db, DashboardTile tile, ExploreSnapshot data, List<string> templates, DateTimeOffset now, CancellationToken ct)
    {
        if ((tile.Product ?? TileAnswers.MostInstalled(data)) is not { } product) return new ProblemData("No software yet.");
        var from = TrendRecorder.WeekOf(TrendRecorder.DayOf(now).AddDays(-tile.Days));
        var rows = await db.SoftwareTrends.AsNoTracking().Where(t => t.Product == product && t.Week >= from).Select(t => new { t.Week, t.Version, t.Devices }).ToListAsync(ct);
        return TileAnswers.Lines(rows.Select(r => (r.Week, r.Version, r.Devices)), "devices", product + (templates.Count > 0 ? ", all TOPdesk templates" : ""), perWeek: true);
    }

    private static async Task<TileData> AlertsAsync(TopFeedDbContext db, DashboardTile tile, List<string> templates, CancellationToken ct)
    {
        // An alert about no device, for example a failed sync, counts on every dashboard.
        var open = db.Alerts.AsNoTracking().Where(a => a.Status == "open");
        if (templates.Count > 0) open = open.Where(a => a.DeviceId == null || db.Devices.Any(d => d.Id == a.DeviceId && templates.Contains(d.TemplateKey!)));
        switch (tile.Kind)
        {
            case DashboardTileKind.Bars:
                var types = await open.GroupBy(a => a.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
                return new BarsData(types.OrderByDescending(t => t.Count).Select(t => new Bar(Display.AlertType(t.Key), t.Count, [])).ToList(), [], "alerts", types.Count == 0 ? "No open alerts" : null);
            case DashboardTileKind.List:
                var newest = await open.OrderByDescending(a => a.FirstRaisedAt).Take(TileAnswers.MaxRows).Select(a => new { a.Title, a.FirstRaisedAt }).ToListAsync(ct);
                return new ListData(["Alert", "Since"], newest.Select(a => new ListRow([a.Title, Fmt.Time(a.FirstRaisedAt)])).ToList(), await open.CountAsync(ct), null);
            default:
                return new NumberData(Fmt.Number(await open.CountAsync(ct)), null);
        }
    }

    private async Task<TileData> IntegrationsAsync(TopFeedDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var minutes = Math.Max(1, configuration.GetValue("Scheduler:IntervalMinutes", 15));
        var rows = (await db.Integrations.AsNoTracking().Where(i => i.Enabled).OrderBy(i => i.Type).ThenBy(i => i.Name).ToListAsync(ct)).Select(i =>
        {
            var health = IntegrationHealth.Of(i, minutes, now);
            return new ListRow([i.Name, Display.Health(health), i.LastSuccessAt is null ? "Never" : Fmt.Time(i.LastSuccessAt)], health switch { "Healthy" => "good", "Degraded" => "warning", "Unhealthy" => "bad", _ => null });
        }).OrderBy(r => r.Tone switch { "bad" => 0, "warning" => 1, null => 2, _ => 3 }).ToList(); // what needs a look must not be behind "+ 4 more"
        return new ListData(["System", "State", "Last sync"], rows, rows.Count, null);
    }

    private static async Task<TileData> NewsAsync(TopFeedDbContext db, List<string> templates, DateTimeOffset now, CancellationToken ct)
    {
        var counts = new List<NewsCounts>();
        foreach (var days in new[] { 1, 7, 30 }) counts.Add(await InventoryNews.CountAsync(db, InventoryNews.Since(days, now), ct));
        ListRow Row(string what, Func<NewsCounts, int> count) => new([what, .. counts.Select(c => Fmt.Number(count(c)))]);
        List<ListRow> rows = [Row("Assets", c => c.Assets), Row("DNS names", c => c.DnsNames), Row("Software products", c => c.Products), Row("Software versions", c => c.Versions), Row("Installed on devices", c => c.Installations)];
        return new ListData(["New", "Today", "7 days", "30 days"], rows, rows.Count, templates.Count > 0 ? "All TOPdesk templates" : null);
    }

    private static async Task<TileData> LastSyncAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var run = await db.SyncRuns.AsNoTracking().Where(r => r.FinishedAt != null).OrderByDescending(r => r.FinishedAt).Select(r => new { r.FinishedAt, r.Status }).FirstOrDefaultAsync(ct);
        return run is null ? new NumberData("None yet", null)
            : new NumberData(run.FinishedAt!.Value.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), $"{Fmt.Date(run.FinishedAt)}, {Display.RunStatus(run.Status)}");
    }

    // ---------- For the pages ----------

    /// <summary>What a tile tells about single devices or people, for the hint before a link is made. Empty for numbers only.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(DashboardConfig config, CancellationToken ct = default)
    {
        var mapping = await settings.MappingAsync(ct);
        string[] people = [Core.Model.FieldKeys.PrimaryUser, Core.Model.FieldKeys.LastLoggedOnUser], devices = [Core.Model.FieldKeys.Hostname, Core.Model.FieldKeys.Serial, Core.Model.FieldKeys.VmName];
        var mapped = mapping.HardwareTemplates.SelectMany(t => t.Fields).ToLookup(f => ExploreFields.TopdeskPrefix + f.TopdeskFieldId, f => f.FieldKey, StringComparer.OrdinalIgnoreCase);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var tile in config.Tiles)
        {
            if (tile is { Source: DashboardSource.Alerts, Kind: DashboardTileKind.List }) names.Add("devices");
            if (tile is not { Source: DashboardSource.Explore, Query: { } q }) continue;
            if (tile.Kind == DashboardTileKind.List && q.View != ExploreView.Software) names.Add("devices");
            var shown = tile.Kind switch { DashboardTileKind.List => q.Columns, DashboardTileKind.Bars => q.GroupBy, _ => [] };
            if (shown.Any(k => k == ExploreFields.AssetId || mapped[k].Any(devices.Contains))) names.Add("devices");
            if (shown.Any(k => k is ExploreFields.AccessPrefix + ExploreFields.AccessAccountNames or ExploreFields.AccessPrefix + Core.Model.FieldKeys.LocalAdmins || mapped[k].Any(people.Contains))) names.Add("users");
        }
        return [.. names];
    }
}
