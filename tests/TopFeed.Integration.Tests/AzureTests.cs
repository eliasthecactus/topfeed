using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

/// <summary>Azure virtual machines in the whole pipeline (demo data) and what stays stored while one is off.</summary>
[Collection("pipeline")]
public sealed class AzureTests
{
    [Fact]
    public async Task Azure_vms_join_the_devices_that_other_sources_know_and_the_unknown_one_is_reported()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await p.RunAsync();

        var rows = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Source == "Azure").OrderBy(r => r.Hostname).ToListAsync());
        Assert.Equal(5, rows.Count);
        var known = rows.Where(r => r.Hostname != "az-srv05").ToList();
        foreach (var r in known)
        {
            Assert.NotNull(r.DeviceId);
            var falcon = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(x => x.Source == "CrowdStrike" && x.Hostname == r.Hostname));
            Assert.Equal(falcon.DeviceId, r.DeviceId);
        }
        var unknown = rows.Single(r => r.Hostname == "az-srv05");
        Assert.Null(unknown.DeviceId);
        Assert.NotNull(unknown.ClusterId);
        Assert.True(await p.QueryAsync(db => db.MacEntries.AnyAsync(m => m.DeviceId == known[0].DeviceId && m.Mac.StartsWith("00:0D:3A"))));
    }

    [Fact]
    public async Task What_azure_reports_only_while_the_vm_runs_stays_when_it_is_off()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        SourceRecord Rec(string os, bool running) => new()
        {
            Source = SourceKind.Azure, RecordId = "4c4c4544-0000-4000-8000-000000000001", LastSeen = running ? now : null,
            Ids = new Identifiers { Hostname = "az-x" }, UnreadFields = running ? [] : [FieldKeys.OsName],
            Fields = new Dictionary<string, FieldValue> { [FieldKeys.OsName] = new(os, now) },
        };
        async Task<string?> StoreAsync(SourceRecord r)
        {
            await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "azure-x", [r], true, true, new MatchSettings(), now, default));
            return Json.Read<SourceRecord>(await p.QueryAsync(db => db.SourceRecords.Where(x => x.IntegrationId == "azure-x").Select(x => x.NormalizedJson).SingleAsync())).Field(FieldKeys.OsName);
        }

        Assert.Equal("Windows Server", await StoreAsync(Rec("Windows Server", running: false))); // never seen running: the image
        Assert.Equal("Windows Server 2022 Datacenter", await StoreAsync(Rec("Windows Server 2022 Datacenter", running: true)));
        Assert.Equal("Windows Server 2022 Datacenter", await StoreAsync(Rec("Windows Server", running: false)));
    }
}
