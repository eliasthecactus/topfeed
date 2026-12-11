using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class OrphanTests
{
    private static SourceRecord Named(SourceKind source, string id, string host, DateTimeOffset? lastSeen) =>
        new() { Source = source, RecordId = id, LastSeen = lastSeen, Ids = new Identifiers { Hostname = host } };

    [Fact]
    public async Task Devices_known_only_to_ad_or_splashtop_become_unknown_devices()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, "ad-extra", [Named(SourceKind.ActiveDirectory, "ad-orphan", "pc-orphan-ad", now.AddDays(-2))], true, true, new MatchSettings(), now, default);
            await RecordStore.UpsertAsync(db, "splashtop-extra", [Named(SourceKind.Splashtop, "st-orphan", "pc-orphan-st", now.AddDays(-1))], true, true, new MatchSettings(), now, default);
            await db.SaveChangesAsync();
        }
        await p.RunAsync();

        var clusters = await p.QueryAsync(db => db.UnknownClusters.Where(c => !c.Resolved).ToListAsync());
        Assert.Contains(clusters, c => c.Sources == "ActiveDirectory" && c.Hostname == "pc-orphan-ad");
        Assert.Contains(clusters, c => c.Sources == "Splashtop" && c.Hostname == "pc-orphan-st");
        // An AD record of a device that a hardware source also knows joins that device's group by name.
        Assert.Contains(clusters, c => c.Hostname == "srv-app17" && c.Sources.Contains("ActiveDirectory") && c.Sources.Contains("VCenter"));
        Assert.DoesNotContain(clusters, c => c.Sources == "ActiveDirectory" && c.Hostname == "srv-app17");
    }

    [Fact]
    public async Task A_source_that_stops_reporting_a_date_keeps_the_last_one()
    {
        await using var p = await Pipeline.CreateAsync();
        var seen = DateTimeOffset.UtcNow.AddDays(-3);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, "vc-extra", [Named(SourceKind.VCenter, "vm-1", "srv-off", seen)], true, true, new MatchSettings(), DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
            // Powered off: vCenter reports no date.
            await RecordStore.UpsertAsync(db, "vc-extra", [Named(SourceKind.VCenter, "vm-1", "srv-off", null)], true, true, new MatchSettings(), DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
        }
        var stored = await p.QueryAsync(db => db.SourceRecords.SingleAsync(r => r.IntegrationId == "vc-extra"));
        Assert.Equal(seen.ToUnixTimeSeconds(), stored.LastSeenAt!.Value.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Sources_grid_is_written_once_and_device_state_is_stored()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SourcesGridFieldId = FakeTopdeskClient.SourcesGridField }, "test");
        await p.RunAsync();

        var device = await p.QueryAsync(db => db.Devices.Where(d => d.SourcesGridHash != null && !d.TopdeskArchived)
            .OrderByDescending(d => db.SourceRecords.Count(r => r.DeviceId == d.Id && !r.IsDeleted)).FirstAsync());
        var grid = p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SourcesGridField);
        var linked = await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId == device.Id && !r.IsDeleted && r.SupersededBy == null));
        Assert.Equal(linked, grid.Count);
        Assert.True(grid.Count >= 2);
        Assert.All(grid, row => Assert.False(string.IsNullOrEmpty(row["source"])));
        Assert.Contains(grid, row => row["source"] == "Intune" && row["url"]!.Contains(row["record_id"]!));

        // A second run changes nothing: no further grid writes.
        var written = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSourcesGrid"));
        Assert.True(written > 0);
        await p.RunAsync();
        Assert.Equal(written, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSourcesGrid")));

        // What the sources show is stored on the device: the demo fleet has a silent device and one in no source.
        var states = await p.QueryAsync(db => db.Devices.GroupBy(d => d.ActivityState).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N));
        Assert.True(states.GetValueOrDefault("inactive") > 0);
        Assert.True(states.GetValueOrDefault("orphan") > 0);
        Assert.True(states.GetValueOrDefault("active") > 100);
    }
}
