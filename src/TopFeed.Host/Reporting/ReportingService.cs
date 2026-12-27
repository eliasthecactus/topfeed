using Microsoft.EntityFrameworkCore;
using TopFeed.Host.Components.Shared;
using TopFeed.Host.Explore;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Reporting;

/// <summary>Puts the tables of the feed together from the data of the Explore page, the saved views and the settings.</summary>
public sealed class ReportingService(ExploreService explore, SettingsStore settings, IDbContextFactory<TopFeedDbContext> dbFactory)
{
    private static readonly ReportingNames Names = new(Display.Source, Display.Field, Display.AlertType, Display.AlertStatus);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Contents(IReadOnlyList<ReportTable> Tables, ReportingConfig Config, ExploreSnapshot Data, IReadOnlyList<ExploreSavedView> Views);

    public async Task<Contents> GetAsync(CancellationToken ct = default)
    {
        var data = await explore.GetAsync(ct: ct);
        var views = await explore.SavedViewsAsync(ct);
        var config = await settings.GetAsync<ReportingConfig>(SettingKeys.Reporting, ct);
        if (!ReferenceEquals(Reconcile(config, data, views), config))
        {
            await _gate.WaitAsync(ct);
            try
            {
                // New TOPdesk fields and views get their column and table now, and keep them.
                config = await settings.GetAsync<ReportingConfig>(SettingKeys.Reporting, ct);
                var next = Reconcile(config, data, views);
                if (!ReferenceEquals(next, config)) await settings.SetAsync(SettingKeys.Reporting, config = next, "reporting feed", ct);
            }
            finally { _gate.Release(); }
        }
        var tables = ReportingTables.Build(new ReportingInput(data, config, views, await settings.MappingAsync(ct), dbFactory, Names), DateTimeOffset.UtcNow);
        return new Contents(tables, config, data, views);
    }

    /// <summary>Changes the settings of the feed as they are stored now, so that a field added in between is kept.</summary>
    public async Task ChangeAsync(Func<ReportingConfig, ReportingConfig> change, string user, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await settings.SetAsync(SettingKeys.Reporting, change(await settings.GetAsync<ReportingConfig>(SettingKeys.Reporting, ct)), user, ct); }
        finally { _gate.Release(); }
    }

    private static ReportingConfig Reconcile(ReportingConfig config, ExploreSnapshot data, IReadOnlyList<ExploreSavedView> views) =>
        ReportingNaming.Reconcile(config, data.Fields, views.Select(v => v.Name).ToList(), ReportingTables.Reserved);
}
