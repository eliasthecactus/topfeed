using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TopFeed.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>Since when software is on a device: the day its source gives, and when a report first listed it.</summary>
[Collection("pipeline")]
public sealed class SoftwareDatesTests
{
    private static readonly DateOnly Day = new(2026, 11, 3);

    private static SoftwareItem Tool(string version, DateOnly? day = null, string name = "Dates Tool") => new(name, version, "Dates Vendor", InstalledOn: day);

    /// <summary>One device with a push agent and an Intune record, whose software lists the test writes itself.</summary>
    internal sealed class Computer(Pipeline p, Guid device, Guid agent, Guid intune)
    {
        public Guid Id => device;

        public static async Task<Computer> CreateAsync(Pipeline p)
        {
            await p.RunAsync();
            var importOn = Json.Write(new Dictionary<string, string> { ["includeSoftware"] = "true" });
            await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s.SetProperty(i => i.SettingsJson, importOn)));
            var pair = await p.QueryAsync(db => (from i in db.SourceRecords.AsNoTracking()
                join a in db.SourceRecords.AsNoTracking() on i.DeviceId equals a.DeviceId
                join d in db.Devices on i.DeviceId equals d.Id
                // Many were seen at the same time, and one of them is left alone by TopFeed: it counts for no software asset.
                where !d.IgnoreDynamicSync
                where i.Source == "Intune" && a.Source == "PushAgent" && i.DeviceId != null && !i.IsDeleted && !a.IsDeleted
                      && !i.IsWeakLink && !a.IsWeakLink && i.SupersededBy == null && a.SupersededBy == null && a.LastSeenAt != null && !i.IdentityUnstable && !a.IdentityUnstable
                orderby a.LastSeenAt descending, d.TopdeskName
                select new { Intune = i.Id, Agent = a.Id, DeviceId = i.DeviceId!.Value }).FirstAsync());
            return new Computer(p, pair.DeviceId, pair.Agent, pair.Intune);
        }

        public async Task ReportAsync(SoftwareItem[] fromAgent, SoftwareItem[]? fromIntune = null)
        {
            var a = Json.Write(new SoftwareReport(fromAgent, true));
            var i = fromIntune is null ? null : Json.Write(new SoftwareReport(fromIntune, true));
            await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"UPDATE source_records SET software_json = {a}::jsonb WHERE id = {agent}"));
            await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"UPDATE source_records SET software_json = {i}::jsonb WHERE id = {intune}"));
            await p.QueryAsync(db => db.Devices.Where(d => d.Id == device).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
            Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        }

        public Task<List<(string Name, string Version, DeviceSoftwareEntity Row)>> SoftwareAsync() => p.QueryAsync(async db =>
            (await (from s in db.DeviceSoftware.AsNoTracking()
                    join v in db.SoftwareVersions on s.VersionId equals v.Id
                    join pr in db.SoftwareProducts on v.ProductId equals pr.Id
                    where s.DeviceId == device
                    orderby pr.DisplayName, v.Version
                    select new { pr.DisplayName, v.Version, Row = s }).ToListAsync()).Select(x => (x.DisplayName, x.Version, x.Row)).ToList());

        public async Task<(string Name, string Version, DeviceSoftwareEntity Row)> OnlyAsync(string name) => Assert.Single(await SoftwareAsync(), s => s.Name == name);

        /// <summary>When each of the two saw the device last, as if they had just reported.</summary>
        public Task SeenAsync(DateTimeOffset byAgent, DateTimeOffset byIntune) => p.QueryAsync(async db =>
        {
            foreach (var r in await db.SourceRecords.Where(r => r.Id == agent || r.Id == intune).ToListAsync())
            {
                r.LastSeenAt = r.Id == agent ? byAgent : byIntune;
                r.NormalizedJson = Json.Write(Json.Read<SourceRecord>(r.NormalizedJson) with { LastSeen = r.LastSeenAt });
            }
            return await db.SaveChangesAsync();
        });

        /// <summary>As if the first report had been then.</summary>
        public Task<int> FirstReportedAsync(DateTimeOffset at) =>
            p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == device).ExecuteUpdateAsync(s => s.SetProperty(x => x.FirstReportedAt, at)));
    }

    [Fact]
    public async Task An_update_hands_the_first_report_on_and_brings_its_own_day()
    {
        await using var p = await Pipeline.CreateAsync();
        var pc = await Computer.CreateAsync(p);
        // The device had other software before, so this product is new and not only new to TopFeed.
        await pc.ReportAsync([Tool("1.0", Day, "Other Tool"), Tool("1.0", Day)]);
        var first = await pc.OnlyAsync("Dates Tool");
        Assert.Equal((Day, false), (first.Row.InstalledOn, first.Row.AlreadyThere));
        Assert.True(first.Row.FirstReportedAt <= DateTimeOffset.UtcNow);
        var monthsAgo = new DateTimeOffset(2026, 8, 1, 9, 30, 0, TimeSpan.Zero);
        await pc.FirstReportedAsync(monthsAgo);

        await pc.ReportAsync([Tool("1.0", Day, "Other Tool"), Tool("2.0", Day.AddDays(10))]);
        var updated = await pc.OnlyAsync("Dates Tool");
        Assert.Equal(("2.0", Day.AddDays(10), monthsAgo, false), (updated.Version, updated.Row.InstalledOn, updated.Row.FirstReportedAt, updated.Row.AlreadyThere));
        // A repair: the same version with a new day.
        await pc.ReportAsync([Tool("1.0", Day, "Other Tool"), Tool("2.0", Day.AddDays(12))]);
        var repaired = await pc.OnlyAsync("Dates Tool");
        Assert.Equal((Day.AddDays(12), monthsAgo), (repaired.Row.InstalledOn, repaired.Row.FirstReportedAt));
        // A source that no longer gives a day: the one of an earlier report would be made up.
        await pc.ReportAsync([Tool("1.0", Day, "Other Tool"), Tool("2.0")]);
        Assert.Null((await pc.OnlyAsync("Dates Tool")).Row.InstalledOn);
    }

    [Fact]
    public async Task What_the_first_list_of_a_device_or_of_a_source_has_was_already_there()
    {
        await using var p = await Pipeline.CreateAsync();
        // The demo devices report for the first time.
        var pc = await Computer.CreateAsync(p);
        var rows = await p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().ToListAsync());
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.True(r.AlreadyThere));

        await pc.ReportAsync([Tool("1.0")]);
        Assert.False((await pc.OnlyAsync("Dates Tool")).Row.AlreadyThere);
        // Now Intune joins with a list of its own. What only Intune knows can have been there for years.
        await pc.ReportAsync([Tool("1.0")], [Tool("1.0", name: "Intune Tool")]);
        Assert.True((await pc.OnlyAsync("Intune Tool")).Row.AlreadyThere);
        Assert.False((await pc.OnlyAsync("Dates Tool")).Row.AlreadyThere);
        // What Intune adds later is new.
        await pc.ReportAsync([Tool("1.0")], [Tool("1.0", name: "Intune Tool"), Tool("1.0", name: "Later Tool")]);
        Assert.False((await pc.OnlyAsync("Later Tool")).Row.AlreadyThere);
    }

    [Fact]
    public async Task Two_sources_that_take_turns_in_reporting_last_rewrite_no_list()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { InstalledSoftwareGridFieldId = FakeTopdeskClient.SoftwareGridField }, "test");
        var pc = await Computer.CreateAsync(p);
        // The demo data of the two is not read again: it would bring its own last-seen dates.
        await p.QueryAsync(db => db.Integrations.Where(i => db.SourceRecords.Any(r => r.IntegrationId == i.Id && (r.Source == "PushAgent" || r.Source == "Intune"))).ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, false)));
        // The agent knows the second one by its MSI code, Intune only by its name.
        var code = new SoftwareItem("Code Tool", "3.0", "Dates Vendor", UpgradeCode: "{23170F69-40C1-2702-0000-000004000000}");
        SoftwareItem[] fromAgent = [Tool("1.0", Day), code with { InstalledOn = Day }, Tool("1.0", name: "Agent Tool")];
        SoftwareItem[] fromIntune = [Tool("1.0", Day.AddDays(9)), code with { UpgradeCode = null, InstalledOn = Day.AddDays(9) }];
        Task<int> WritesAsync() => p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskInstalledSoftwareGrid" || a.Kind == "TopdeskSoftwareGrid"));

        var now = DateTimeOffset.UtcNow.AddMinutes(-90);
        await pc.SeenAsync(now, now.AddMinutes(-20));
        await pc.ReportAsync(fromAgent, fromIntune);
        var written = await WritesAsync();
        Assert.True(written > 0);
        for (var turn = 1; turn <= 4; turn++)
        {
            var (agentAt, intuneAt) = (now.AddMinutes(turn * 15), now.AddMinutes(turn * 15 + (turn % 2 == 0 ? -5 : 5)));
            await pc.SeenAsync(agentAt, intuneAt);
            await pc.ReportAsync(fromAgent, fromIntune);
            Assert.Equal(written, await WritesAsync());
            // The demo's own titles are still on the device: they wait to be removed.
            var rows = (await pc.SoftwareAsync()).Where(r => r.Name is "Agent Tool" or "Code Tool" or "Dates Tool").ToList();
            Assert.Equal([("Agent Tool", "PushAgent", ""), ("Code Tool", "PushAgent", "Intune"), ("Dates Tool", "PushAgent", "Intune")], rows.Select(r => (r.Name, r.Row.Source, r.Row.OtherSources)));
            Assert.All(rows.Skip(1), r => Assert.Equal(Day, r.Row.InstalledOn));   // the agent's day, too
            // The last-seen date is the one of the newest report, so the turns were really taken.
            var newest = agentAt > intuneAt ? agentAt : intuneAt;
            Assert.All(rows.Skip(1), r => Assert.InRange(r.Row.LastSeenAt!.Value - newest, TimeSpan.FromMilliseconds(-1), TimeSpan.FromMilliseconds(1)));
        }

        // Nor when Intune no longer lists one of them.
        await pc.ReportAsync(fromAgent, [fromIntune[1]]);
        Assert.Equal(("PushAgent", ""), ((await pc.OnlyAsync("Dates Tool")).Row.Source, (await pc.OnlyAsync("Dates Tool")).Row.OtherSources));
        Assert.Equal(written, await WritesAsync());
        // A change is still written: now only Intune lists the other one.
        await pc.ReportAsync([fromAgent[0], fromAgent[2]], [fromIntune[1]]);
        Assert.Equal(("Intune", ""), ((await pc.OnlyAsync("Code Tool")).Row.Source, (await pc.OnlyAsync("Code Tool")).Row.OtherSources));
        Assert.True(await WritesAsync() > written);
    }

    [Fact]
    public async Task Software_another_source_lists_too_is_not_agent_only()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var pc = await Computer.CreateAsync(p);
        await settings.SetAsync(SettingKeys.Rules, await settings.RulesAsync() with { PushOnlySoftwareMinDevices = 50 }, "test");
        Task<SoftwareVersionEntity> VersionAsync(string name) => p.QueryAsync(db => (from v in db.SoftwareVersions.AsNoTracking()
            join pr in db.SoftwareProducts on v.ProductId equals pr.Id where pr.DisplayName == name select v).SingleAsync());

        await pc.ReportAsync([Tool("1.0"), Tool("1.0", name: "Agent Tool")], [Tool("1.0")]);
        Assert.Equal("PushAgent", (await pc.OnlyAsync("Dates Tool")).Row.Source);
        var (both, alone) = (await VersionAsync("Dates Tool"), await VersionAsync("Agent Tool"));
        Assert.Equal(["Intune", "PushAgent"], both.SourcesCsv.Split(',').Order());
        Assert.Equal("PushAgent", alone.SourcesCsv);
        Assert.NotNull(both.TopdeskAssetId);
        Assert.Null(alone.TopdeskAssetId);   // fewer than 50 devices

        // Intune lists it as well from now on: that is enough.
        await pc.ReportAsync([Tool("1.0"), Tool("1.0", name: "Agent Tool")], [Tool("1.0"), Tool("1.0", name: "Agent Tool")]);
        Assert.NotNull((await VersionAsync("Agent Tool")).TopdeskAssetId);
    }

    [Fact]
    public async Task Another_source_that_takes_a_product_over_keeps_its_first_report()
    {
        await using var p = await Pipeline.CreateAsync();
        var pc = await Computer.CreateAsync(p);
        await pc.ReportAsync([Tool("1.0", Day, "Other Tool")], [Tool("1.0"), Tool("1.0", name: "Intune Tool")]);
        var monthsAgo = new DateTimeOffset(2026, 8, 1, 9, 30, 0, TimeSpan.Zero);
        await pc.FirstReportedAsync(monthsAgo);
        // Intune's software import is switched off: its rows go at once, and the agent lists the product from now on.
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s.SetProperty(i => i.SettingsJson, "{}")));
        await pc.ReportAsync([Tool("1.0", Day, "Other Tool"), Tool("1.1", Day)]);
        var kept = await pc.OnlyAsync("Dates Tool");
        Assert.Equal(("1.1", "PushAgent", monthsAgo, true), (kept.Version, kept.Row.Source, kept.Row.FirstReportedAt, kept.Row.AlreadyThere));
        Assert.DoesNotContain(await pc.SoftwareAsync(), s => s.Name == "Intune Tool");
    }

    [Fact]
    public async Task Merged_products_keep_the_earlier_report_and_the_day_one_of_them_has()
    {
        await using var p = await Pipeline.CreateAsync();
        var pc = await Computer.CreateAsync(p);
        await pc.ReportAsync([Tool("1.0")]);
        var row = await pc.OnlyAsync("Dates Tool");
        DateTimeOffset now = DateTimeOffset.UtcNow, before = new(2026, 8, 1, 9, 30, 0, TimeSpan.Zero);
        await p.QueryAsync(db =>
        {
            var twin = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "msi:dates-twin", DisplayName = "DATES TOOL", Publisher = "Dates Vendor", CreatedAt = now };
            var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = twin.Id, Version = "1.0", CreatedAt = now };
            db.SoftwareProducts.Add(twin);
            db.SoftwareVersions.Add(version);
            db.DeviceSoftware.Add(new DeviceSoftwareEntity { DeviceId = pc.Id, VersionId = version.Id, Source = "Intune", LastSeenAt = now, InstalledOn = Day, FirstReportedAt = before, AlreadyThere = true });
            return db.SaveChangesAsync();
        });
        await using (var db = await p.DbFactory.CreateDbContextAsync()) Assert.Equal(1, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
        var merged = Assert.Single(await pc.SoftwareAsync(), s => s.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Equal((Day, before, true), (merged.Row.InstalledOn, merged.Row.FirstReportedAt, merged.Row.AlreadyThere));
    }

    [Fact]
    public async Task Software_from_before_the_update_counts_as_already_there()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var count = await db.DeviceSoftware.CountAsync();
        var migrations = db.Database.GetMigrations().ToList();
        var own = migrations.Single(m => m.EndsWith("_SoftwareDates", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(migrations[migrations.IndexOf(own) - 1]);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.Database.MigrateAsync();
        var rows = await db.DeviceSoftware.AsNoTracking().ToListAsync();
        Assert.Equal(count, rows.Count);
        Assert.All(rows, r => Assert.True(r.AlreadyThere && r.FirstReportedAt > from && r.InstalledOn is null));
    }

    [Fact]
    public async Task The_page_of_a_product_has_both_dates_and_a_machine_without_an_asset_only_the_day()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var product = await db.ClusterSoftware.Where(c => c.InstalledOn != null)
            .Join(db.SoftwareVersions, c => c.VersionId, v => v.Id, (c, v) => v.ProductId).Where(id => db.DeviceSoftware.Any(s => db.SoftwareVersions.Any(v => v.Id == s.VersionId && v.ProductId == id))).FirstAsync();
        var page = (await ProductInstallations.LoadAsync(db, product))!;
        Assert.All(page.Installs, i => Assert.NotNull(i.InstalledOn));
        Assert.All(page.Installs, i => Assert.Equal(i.DeviceId is not null, i.FirstReportedAt is not null));
        Assert.Contains(page.Installs, i => i.ClusterId is not null);
        // A run without news changes nothing.
        var rows = await db.DeviceSoftware.AsNoTracking().OrderBy(s => s.DeviceId).ThenBy(s => s.VersionId).Select(s => new { s.InstalledOn, s.FirstReportedAt, s.AlreadyThere }).ToListAsync();
        await p.QueryAsync(x => x.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.Equal(rows, await db.DeviceSoftware.AsNoTracking().OrderBy(s => s.DeviceId).ThenBy(s => s.VersionId).Select(s => new { s.InstalledOn, s.FirstReportedAt, s.AlreadyThere }).ToListAsync());
    }

    [Fact]
    public void The_day_an_agent_sends_is_read_and_one_that_is_none_costs_only_itself()
    {
        // As the agents send it (snake_case, see Endpoints.IngestJson).
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };
        var payload = JsonSerializer.Deserialize<PushPayload>($$"""
            {"schema_version":"1.0","agent_id":"{{Guid.NewGuid()}}","collected_at":"{{DateTimeOffset.UtcNow:O}}","hostname":"SW-01","software_inventory_complete":true,
             "software":[{"name":"A","version":"1","installed_on":"2026-11-03"},{"name":"B","version":"1","installed_on":"3.11.2026"},
                         {"name":"C","version":"1","installed_on":null},{"name":"D","version":"1"}]}
            """, options)!;
        Assert.Empty(PushIngest.Validate(payload));
        Assert.Equal([Day, null, null, null], PushIngest.ToRecord(payload, DateTimeOffset.UtcNow).Software!.Items.Select(i => i.InstalledOn));
    }
}
