using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Host.Card;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>One spelling for operating systems, from what the sources send to TOPdesk, Explore, the card and the daily numbers.</summary>
[Collection("pipeline")]
public sealed class OperatingSystemTests
{
    private static Task<Dictionary<string, (Guid Id, string Merged, string? Asset)>> DevicesAsync(Pipeline p) => p.QueryAsync(async db =>
        (await db.Devices.AsNoTracking().Where(d => !d.TopdeskArchived).Select(d => new { d.Id, d.MergedJson, d.TopdeskAssetId }).ToListAsync())
        .GroupBy(d => Field(d.MergedJson, FieldKeys.Hostname)?.Value.Split('.')[0] ?? "").ToDictionary(g => g.Key, g => (g.First().Id, g.First().MergedJson, (string?)g.First().TopdeskAssetId), StringComparer.OrdinalIgnoreCase));

    private static MergedField? Field(string merged, string key) => Json.Read<Dictionary<string, MergedField>>(merged).GetValueOrDefault(key);

    [Fact]
    public async Task Every_source_ends_in_the_same_name_in_TOPdesk_Explore_and_the_card()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var devices = await DevicesAsync(p);
        string? Name(string host) => Field(devices[host].Merged, FieldKeys.OsName)?.Value;

        Assert.Equal(["Ubuntu 24.04", "Ubuntu 22.04", "Red Hat Enterprise Linux 9", "Debian 12", "SUSE Linux Enterprise Server 15", "Rocky Linux 9"],
            new[] { "lx-app00", "lx-app03", "lx-app06", "lx-app09", "lx-app12", "lx-app15" }.Select(Name));
        Assert.Equal("Windows Server 2022 Standard", Name("srv-app01"));
        Assert.Equal("Windows 11 Enterprise", Name("nb-1001"));
        Assert.Equal("24H2", Field(devices["nb-1001"].Merged, FieldKeys.OsRelease)?.Value);
        // VMware Tools only say "Ubuntu Linux", and this server has no agent.
        Assert.Equal(SourceKind.CrowdStrike, Field(devices["lx-app03"].Merged, FieldKeys.OsName)?.Source);
        Assert.DoesNotContain(devices.Values, d => Field(d.Merged, FieldKeys.OsName)?.Value is { } n && (n.Contains("Microsoft") || n.Contains("bit)") || n.Contains("LTS")));

        // Written to TOPdesk once, together with the other changes of the device, and then never again.
        var written = p.Topdesk.Writes.Where(w => w.Payload.ContainsKey("os")).ToList();
        Assert.NotEmpty(written);
        Assert.Equal(written.Count, written.Select(w => w.Target).Distinct().Count());
        Assert.Equal("Windows 11 Enterprise", written.Single(w => w.Target == devices["nb-1001"].Asset).Payload["os"]);
        await p.RunAsync();
        await p.RunAsync();
        Assert.Equal(written.Count, p.Topdesk.Writes.Count(w => w.Payload.ContainsKey("os")));

        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var data = await p.QueryAsync(db => ExploreLoader.LoadAsync(db, mapping, new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, default));
        string?[] Shown(string host)
        {
            var device = data.Devices.Single(d => d.Id == devices[host].Id);
            return new[] { ExploreFields.Os, ExploreFields.OsVersion, ExploreFields.OsEdition, ExploreFields.OsRelease, ExploreFields.OsBuild }.Select(f => ExploreEngine.DeviceValue(device, f)).ToArray();
        }
        Assert.Equal(["Windows 11", "Windows 11 24H2", "Enterprise", "24H2", "26100.2605"], Shown("nb-1001"));
        Assert.Equal(["Windows Server 2022", "Windows Server 2022", "Standard", null, "20348.2966"], Shown("srv-app01"));
        Assert.Equal(["Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9.4", null, null, "9.4"], Shown("lx-app06"));

        var cards = new AssetCardService(p.DbFactory, p.Services.GetRequiredService<IntegrationStore>(), p.Services.GetRequiredService<SettingsStore>());
        async Task<string?> CardAsync(string host) => ((DeviceAssetCard)(await cards.LoadAsync(devices[host].Asset!, false, default))!).Facts.Single(f => f.Label == "Operating system").Value;
        Assert.Equal("Windows 11 Enterprise 24H2 (26100.2605)", await CardAsync("nb-1001"));
        Assert.Equal("Red Hat Enterprise Linux 9.4", await CardAsync("lx-app06"));
    }

    [Fact]
    public async Task The_first_sync_after_the_update_merges_every_device()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        Assert.Contains("Devices merged: 0", (await p.RunAsync()).Summary);
        // As the version before left it: the names of the sources, and a merge an hour ago without a number.
        await p.QueryAsync(async db =>
        {
            await db.Database.ExecuteSqlAsync($$"""
                update devices set merged_json = jsonb_set(merged_json, '{os_name,value}', '"Microsoft Windows 11 Enterprise"') - 'os_release' where merged_json -> 'os_name' ->> 'value' = 'Windows 11 Enterprise'
                """);
            var s = await db.Settings.SingleAsync(x => x.Key == SyncOrchestrator.RemergeStateKey);
            s.ValueJson = Json.Write(new { LastRemerge = DateTimeOffset.UtcNow.AddHours(-1) });
            return await db.SaveChangesAsync();
        });
        var run = await p.RunAsync();
        Assert.Contains("Merge after the update", run.Summary);
        var device = (await DevicesAsync(p))["nb-1001"];
        Assert.Equal(("Windows 11 Enterprise", "24H2"), (Field(device.Merged, FieldKeys.OsName)?.Value, Field(device.Merged, FieldKeys.OsRelease)?.Value));
        run = await p.RunAsync();
        Assert.DoesNotContain("Merge after the update", run.Summary);
        Assert.Contains("Devices merged: 0", run.Summary);
    }

    [Fact]
    public async Task The_daily_numbers_of_before_get_the_new_names_and_keep_their_totals()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var day = TrendRecorder.DayOf(DateTimeOffset.UtcNow).AddDays(-3);
        TrendCountEntity Row(string measure, string value, int count, string template = "") => new() { Day = day, Measure = measure, Value = value, Template = template, Count = count };
        await p.QueryAsync(async db =>
        {
            db.TrendCounts.AddRange(
                Row(TrendRecorder.OperatingSystem, "Microsoft Windows 11 Enterprise", 40), Row(TrendRecorder.OperatingSystem, "Windows 11", 5), Row(TrendRecorder.OperatingSystem, "Windows 11 Enterprise", 2),
                Row(TrendRecorder.OperatingSystem, "Windows", 7), Row(TrendRecorder.OperatingSystem, "", 3), Row(TrendRecorder.OperatingSystem, "Our own client", 1),
                Row(TrendRecorder.OperatingSystem, "Microsoft Windows 11 Enterprise", 30, "computer"), Row(TrendRecorder.OperatingSystem, "Windows 11", 4, "computer"),
                Row(TrendRecorder.OperatingSystemVersion, "Microsoft Windows 11 Enterprise 26100.2605", 40), Row(TrendRecorder.OperatingSystemVersion, "Windows 26100.1742", 6),
                Row(TrendRecorder.OperatingSystemVersion, "Ubuntu 24.04.1 LTS 24.04", 2), Row(TrendRecorder.OperatingSystemVersion, "macOS 14.5", 1),
                // Another measure that has such a text stays as it is.
                Row(TrendRecorder.Template, "Microsoft Windows 11 Enterprise", 9));
            return await db.SaveChangesAsync();
        });
        await p.RunAsync();
        var rows = await p.QueryAsync(db => db.TrendCounts.AsNoTracking().Where(t => t.Day == day).OrderBy(t => t.Count).Select(t => new { t.Measure, t.Template, t.Value, t.Count }).ToListAsync());
        (string, int)[] Of(string measure, string template = "") => rows.Where(r => r.Measure == measure && r.Template == template).Select(r => (r.Value, r.Count)).ToArray();
        Assert.Equal([("Our own client", 1), ("", 3), ("Windows", 7), ("Windows 11", 47)], Of(TrendRecorder.OperatingSystem));
        Assert.Equal([("Windows 11", 34)], Of(TrendRecorder.OperatingSystem, "computer"));
        Assert.Equal([("macOS 14.5", 1), ("Ubuntu 24.04", 2), ("Windows 11 24H2", 46)], Of(TrendRecorder.OperatingSystemVersion));
        Assert.Equal([("Microsoft Windows 11 Enterprise", 9)], Of(TrendRecorder.Template));
    }
}
