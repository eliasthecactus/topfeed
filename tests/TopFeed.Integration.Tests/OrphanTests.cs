using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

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
}
