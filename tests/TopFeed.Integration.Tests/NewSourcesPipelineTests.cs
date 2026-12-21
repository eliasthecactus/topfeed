using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>SentinelOne and Tenable OT Security in the whole pipeline (demo data).</summary>
[Collection("pipeline")]
public sealed class NewSourcesPipelineTests
{
    [Fact]
    public async Task Agents_join_their_devices_and_ot_assets_are_reported_as_unknown_devices()
    {
        await using var p = await Pipeline.CreateAsync();
        var store = p.Services.GetRequiredService<IntegrationStore>();
        foreach (var type in new[] { IntegrationType.SentinelOne, IntegrationType.TenableOt })
            await store.SaveAsync(new IntegrationEntity { Id = type.ToString().ToLowerInvariant(), Type = type.ToString(), Name = type.ToString(), Enabled = true, UseFake = true, DryRun = true, IntervalMinutes = 60 },
                new Dictionary<string, string>(), "test");
        await p.RunAsync();
        await p.RunAsync();

        var rows = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted).ToListAsync());
        var falcon = rows.Where(r => r.Source == "CrowdStrike" && r.Serial != null).ToLookup(r => r.Serial);
        var agents = rows.Where(r => r.Source == "SentinelOne" && r.Serial != null).ToList();
        Assert.NotEmpty(agents);
        Assert.All(agents, r => Assert.Contains(falcon[r.Serial], f => f.DeviceId == r.DeviceId && f.ClusterId == r.ClusterId));

        var ot = rows.Where(r => r.Source == "TenableOt").ToList();
        Assert.Equal(7, ot.Count);
        var plc = ot.Single(r => r.Hostname == "plc-turbine-1");
        Assert.Null(plc.DeviceId);
        Assert.NotNull(plc.ClusterId);
        // The server Tenable hears on the network is the one vCenter reports: same name, same MAC address.
        var server = ot.Single(r => r.RecordId.EndsWith("07", StringComparison.Ordinal) && r.DeviceId != null);
        Assert.Contains(rows, r => r.Source == "VCenter" && r.DeviceId == server.DeviceId);
    }
}
