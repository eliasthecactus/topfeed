using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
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

    [Fact]
    public async Task Risk_values_of_three_sources_are_written_to_mapped_topdesk_fields()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.Services.GetRequiredService<IntegrationStore>().SaveAsync(
            new IntegrationEntity { Id = "ot", Type = nameof(IntegrationType.TenableOt), Name = "ot", Enabled = true, UseFake = true, DryRun = false, IntervalMinutes = 60 }, new Dictionary<string, string>(), "test");
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = [.. t.Fields, new(FieldKeys.RiskScore, "risk_score"), new(FieldKeys.RiskLevel, "risk_level"), new(FieldKeys.ZeroTrustScore, "zero_trust_score")],
            }).ToList(),
        }, "test");
        await p.RunAsync();
        await p.RunAsync();

        foreach (var (source, key, field) in new[]
                 {
                     ("TenableOt", FieldKeys.RiskScore, "risk_score"), ("Intune", FieldKeys.RiskLevel, "risk_level"), ("CrowdStrike", FieldKeys.ZeroTrustScore, "zero_trust_score"),
                 })
        {
            var written = 0;
            foreach (var r in await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Source == source && r.DeviceId != null && !r.IsDeleted
                         && db.Devices.Any(d => d.Id == r.DeviceId && !d.TopdeskArchived && !d.IgnoreDynamicSync && d.ActivityState == "active")).ToListAsync()))
            {
                var assetId = await p.QueryAsync(db => db.Devices.Where(d => d.Id == r.DeviceId).Select(d => d.TopdeskAssetId).SingleAsync());
                var value = (await p.Topdesk.GetAssetAsync(assetId, default))!.Fields.GetValueOrDefault(field);
                Assert.Equal(Json.Read<SourceRecord>(r.NormalizedJson).Field(key), value);
                if (value is not null) written++;
            }
            Assert.True(written > 0, $"{source}: no asset has a value in {field}");
        }
    }
}
