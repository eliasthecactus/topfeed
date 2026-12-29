using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Host.Dashboards;
using TopFeed.Host.Explore;
using TopFeed.Host.Jobs;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>What a tile says, without a database.</summary>
public sealed class DashboardTileTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static ExploreDevice Device(int n, string? encryption, string os = "Windows 11") => new()
    {
        Id = Guid.NewGuid(), Name = $"PC-{n}", AssetId = $"PC-{n}", Template = "Computer", TemplateKey = "computer", Status = "in use", LastSeen = Now, Activity = "active",
        Facts = new[] { (ExploreFields.Encryption, encryption), (ExploreFields.Os, os) }.Where(f => f.Item2 is not null).ToDictionary(f => f.Item1, f => f.Item2!),
        Installs = [new ExploreInstall("Zip", n % 2 == 0 ? "24.9" : "24.10", "Vendor", "Intune", Now)],
    };

    private static ExploreSnapshot Data(params ExploreDevice[] devices) => new() { Devices = devices, Fields = ExploreFields.BuiltIn, LoadedAt = Now };

    private static TileData Answer(string key, ExploreSnapshot data, Func<DashboardTile, DashboardTile>? change = null) =>
        TileAnswers.Explore(change is null ? DashboardCatalog.New(key) : change(DashboardCatalog.New(key)), data, data, Now);

    [Fact]
    public void A_share_is_of_the_devices_that_report_and_names_the_others()
    {
        var data = Data(Device(1, "On"), Device(2, "On"), Device(3, "Off"), Device(4, "Suspended or not finished"), Device(5, null), Device(6, null));
        Assert.Equal(new ShareData(2, 4, 2, null), Answer("encryption", data));
        // Nobody reports it: neither 0 % nor 100 %.
        Assert.Equal(new ShareData(0, 0, 6, null), Answer("bios-password", data));
        Assert.IsType<ProblemData>(Answer("encryption", data, t => t with { Values = [] }));
    }

    [Fact]
    public void A_tile_about_a_field_that_is_gone_says_so_and_does_not_count_all_devices()
    {
        var data = Data(Device(1, "On"));
        foreach (var query in new[]
                 {
                     ExploreQuery.Default with { Filters = [new ExploreFilter("td.room", ExploreOp.Is, ["1"])] },
                     ExploreQuery.Default with { GroupBy = ["td.room"] },
                 })
            Assert.Contains("\"room\"", Assert.IsType<ProblemData>(Answer("devices", data, t => t with { Query = query })).Text);
    }

    [Fact]
    public void Bars_put_devices_without_a_value_last_and_give_a_state_its_colour()
    {
        var data = Data(Device(1, "Off"), Device(2, "Off"), Device(3, "On"), Device(4, null), Device(5, null), Device(6, null), Device(7, "Off", "Ubuntu"));
        var bars = Assert.IsType<BarsData>(Answer("os", data, t => t with { Query = t.Query! with { GroupBy = [ExploreFields.Encryption] } }));
        Assert.Equal([("Off", 3), ("On", 1), ("Not reported", 3)], bars.Bars.Select(b => (b.Name, b.Count)));

        var split = Assert.IsType<BarsData>(Answer("encryption-os", data));
        Assert.Equal([("On", 1), ("Off", 2), ("Not reported", 0)], split.Legend.Select(l => (l.Name, l.Slot)));
        Assert.Equal([("Windows 11", 6), ("Ubuntu", 1)], split.Bars.Select(b => (b.Name, b.Count)));
        Assert.Equal([("On", 1), ("Off", 2), ("Not reported", 3)], split.Bars[0].Parts.Select(p => (p.Name, p.Count)));
    }

    [Fact]
    public void The_versions_are_of_the_chosen_product_or_the_most_installed_one()
    {
        var data = Data(Device(1, "On"), Device(2, "On"), Device(3, "On"));
        var versions = Assert.IsType<BarsData>(Answer("product-versions", data));
        Assert.Equal("Zip", versions.Note);
        Assert.Equal([("24.10", 2), ("24.9", 1)], versions.Bars.Select(b => (b.Name, b.Count)));
        Assert.Empty(Assert.IsType<BarsData>(Answer("product-versions", data, t => t with { Product = "Other" })).Bars);
        Assert.IsType<ProblemData>(Answer("product-versions", Data()));
    }

    [Fact]
    public void Lines_keep_the_most_frequent_values_and_add_up_the_others()
    {
        var day = new DateOnly(2026, 12, 1);
        var counts = Enumerable.Range(0, 9).SelectMany(v => new[] { (day, $"V{v}", 10 + v), (day.AddDays(3), $"V{v}", 20 - v) }).Append((day.AddDays(3), TileAnswers.NotReported, 99)).ToList();
        var lines = Assert.IsType<LineData>(TileAnswers.Lines(counts, "devices", null, perWeek: false));
        Assert.Equal([day, day.AddDays(3)], lines.Days);
        Assert.Equal(["V0", "V1", "V2", "V3", "V4", "V5", "Other (3)", "Not reported"], lines.Series.Select(s => s.Name));
        Assert.Equal([16 + 17 + 18, 14 + 13 + 12], lines.Series[6].Values);
        Assert.Equal([0, 99], lines.Series[7].Values);
        // Another ranking the next day, the same colours.
        var turned = Assert.IsType<LineData>(TileAnswers.Lines(counts.Select(c => (c.Item1, c.Item2, c.Item2 == "V5" ? 500 : c.Item3)), "devices", null, perWeek: false));
        Assert.Equal("V5", turned.Series[0].Name);
        Assert.Equal(lines.Series.Take(6).Select(s => (s.Name, s.Slot)).Order(), turned.Series.Take(6).Select(s => (s.Name, s.Slot)).Order());
        Assert.IsType<ProblemData>(TileAnswers.Lines([], "devices", null, perWeek: false));
    }

    [Fact]
    public void The_dashboards_TopFeed_brings_along_fit_on_a_screen_and_every_ready_tile_is_complete()
    {
        foreach (var t in DashboardCatalog.Templates) Assert.True(DashboardLayout.Fits(DashboardCatalog.Config(t.Key).Tiles), t.Name);
        Assert.False(DashboardLayout.Fits(Enumerable.Range(0, 8).Select(_ => DashboardCatalog.New("os-time")).ToList()));
        foreach (var (key, ready) in DashboardCatalog.Tiles)
        {
            Assert.True(ready.Tile.Title.Length > 0 && ready.Help.EndsWith('.'), key);
            Assert.Equal(ready.Tile.Source == DashboardSource.Explore, ready.Tile.Query is not null);
            Assert.All((ready.Tile.Query?.GroupBy ?? []).Concat(ready.Tile.Query?.Filters.Select(f => f.Field) ?? []).Concat(ready.Tile.Query?.Columns ?? []),
                f => Assert.Contains(ExploreFields.BuiltIn, b => b.Key == f));
        }
        // Two tiles made from the same one are two tiles.
        Assert.NotEqual(DashboardCatalog.New("os").Id, DashboardCatalog.New("os").Id);
    }

    [Fact]
    public void Tiles_in_a_row_are_as_wide_as_the_screen_allows()
    {
        var tiles = new[] { "devices", "active", "not-seen", "last-sync", "os", "os-version", "templates", "sources", "devices-time" }.Select(k => (DashboardCatalog.New(k), (TileData)new NumberData("1", null))).ToList();
        var rows = DashboardLayout.Rows(new DashboardView(Guid.NewGuid(), "Test", tiles, null));
        Assert.Equal([4, 3, 2], rows.Select(r => r.Tiles.Count));
        Assert.Equal([true, false, false], rows.Select(r => r.Low));
        Assert.InRange(rows[1].Lines, 6, 12);
    }
}

/// <summary>The dashboards with the data of a whole sync.</summary>
[Collection("pipeline")]
public sealed class DashboardServiceTests
{
    private static DashboardService Service(Pipeline p) => new(p.DbFactory,
        new ExploreService(p.DbFactory, p.Services.GetRequiredService<SettingsStore>(), p.Services.GetRequiredService<IntegrationStore>(), p.Services.GetRequiredService<ITopdeskClientFactory>(), NullLogger<ExploreService>.Instance),
        p.Services.GetRequiredService<SettingsStore>(), p.Configuration);

    private static T Tile<T>(DashboardView view, string title) where T : TileData => Assert.IsType<T>(view.Tiles.Single(t => t.Tile.Title == title).Data);

    [Fact]
    public async Task Every_ready_tile_has_an_answer_and_the_numbers_are_those_of_the_database()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var service = Service(p);
        var id = await service.CreateAsync("Everything", new DashboardConfig { Tiles = DashboardCatalog.Tiles.Keys.Select(DashboardCatalog.New).ToList() }, "test");
        var view = await service.ViewAsync((await service.GetAsync(id))!);
        Assert.All(view.Tiles, t => Assert.False(t.Data is ProblemData, $"{t.Tile.Title}: {(t.Data as ProblemData)?.Text}"));
        Assert.NotNull(view.SyncedAt);

        var devices = await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null && !d.TopdeskArchived));
        Assert.Equal(devices.ToString(), Tile<NumberData>(view, "Devices").Value);
        Assert.Equal(devices, Tile<LineData>(view, "Devices over time").Series.Single().Values.Single());
        Assert.Equal(devices, Tile<BarsData>(view, "Operating systems").Bars.Sum(b => b.Count));
        var share = Tile<ShareData>(view, "Drive encryption");
        Assert.True(share.Part > 0);
        Assert.Equal(devices, share.Of + share.NotReported);
        // Per day and now, the same.
        Assert.Equal(share.Part, Tile<LineData>(view, "Drive encryption over time").Series.Single(s => s.Name == "On").Values[^1]);
        Assert.Equal((await p.QueryAsync(db => db.Alerts.CountAsync(a => a.Status == "open"))).ToString(), Tile<NumberData>(view, "Open alerts").Value);
        Assert.Equal((await p.QueryAsync(db => db.UnknownClusters.CountAsync(c => !c.Resolved))).ToString(), Tile<NumberData>(view, "Not in TOPdesk").Value);
        Assert.NotEmpty(Tile<ListData>(view, "Connected systems").Rows);
    }

    [Fact]
    public async Task The_chosen_templates_apply_to_devices_trends_and_alerts()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var service = Service(p);
        var key = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).GroupBy(d => d.TemplateKey).OrderBy(g => g.Count()).Select(g => g.Key).FirstAsync());
        var id = await service.CreateAsync("Some", new DashboardConfig { Templates = [key!], Tiles = [.. new[] { "devices", "templates", "devices-time", "encryption-time", "sources", "alerts" }.Select(DashboardCatalog.New)] }, "test");
        var view = await service.ViewAsync((await service.GetAsync(id))!);
        var devices = await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null && !d.TopdeskArchived && d.TemplateKey == key));
        Assert.True(devices < await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null && !d.TopdeskArchived)));
        Assert.Equal(devices.ToString(), Tile<NumberData>(view, "Devices").Value);
        Assert.Equal(devices, Assert.Single(Tile<BarsData>(view, "TOPdesk templates").Bars).Count);
        Assert.Equal(devices, Tile<LineData>(view, "Devices over time").Series.Single().Values.Single());
        Assert.Equal(devices, Tile<LineData>(view, "Drive encryption over time").Series.Sum(s => s.Values.Single()));
        Assert.All(Tile<BarsData>(view, "Reported by").Bars, b => Assert.InRange(b.Count, 1, devices));
        Assert.Equal((await p.QueryAsync(db => db.Alerts.CountAsync(a => a.Status == "open" && (a.DeviceId == null || db.Devices.Any(d => d.Id == a.DeviceId && d.TemplateKey == key))))).ToString(),
            Tile<NumberData>(view, "Open alerts").Value);
    }

    [Fact]
    public async Task A_change_shows_at_once_and_is_in_the_audit_log_and_two_admins_keep_both_tiles()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var service = Service(p);
        var id = await service.CreateAsync("Office", DashboardCatalog.Config("empty"), "anna");
        var stale = (await service.GetAsync(id))!;
        Assert.Empty((await service.ViewAsync(stale)).Tiles);
        await service.ChangeAsync(id, d => d with { Config = d.Config with { Tiles = [.. d.Config.Tiles, DashboardCatalog.New("devices")] } }, "tile added", "anna");
        await service.ChangeAsync(id, d => d with { Name = "Office 2", Config = d.Config with { Tiles = [.. d.Config.Tiles, DashboardCatalog.New("os")] } }, "tile added", "ben");
        var now = (await service.GetAsync(id))!;
        Assert.Equal(("Office 2", "ben"), (now.Name, now.UpdatedBy));
        Assert.Equal(["Devices", "Operating systems"], (await service.ViewAsync(now)).Tiles.Select(t => t.Tile.Title));
        await service.DeleteAsync(id, "ben");
        Assert.Null(await service.GetAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ChangeAsync(id, d => d, "changed", "ben"));
        Assert.Equal(["created (0 tiles)", "tile added (1 tile)", "tile added (2 tiles)", "deleted"],
            await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "dashboard").OrderBy(a => a.Id).Select(a => a.NewValue).ToListAsync()));
    }

    [Fact]
    public async Task Tiles_that_name_devices_or_users_are_found()
    {
        await using var p = await Pipeline.CreateAsync();
        var service = Service(p);
        Task<IReadOnlyList<string>> Names(params DashboardTile[] tiles) => service.NamesAsync(new DashboardConfig { Tiles = [.. tiles] });
        Assert.Empty(await Names(DashboardCatalog.New("devices"), DashboardCatalog.New("os"), DashboardCatalog.New("alerts"), DashboardCatalog.New("alerts-type"), DashboardCatalog.New("integrations")));
        Assert.Equal(["devices"], await Names(DashboardCatalog.New("not-encrypted")));
        Assert.Equal(["devices"], await Names(DashboardCatalog.New("alerts-list")));
        var user = (await p.Services.GetRequiredService<SettingsStore>().MappingAsync()).HardwareTemplates.SelectMany(t => t.Fields).First(f => f.FieldKey == Core.Model.FieldKeys.PrimaryUser);
        var perUser = DashboardCatalog.New("os") with { Query = ExploreQuery.Default with { GroupBy = [ExploreFields.TopdeskPrefix + user.TopdeskFieldId] } };
        Assert.Equal(["users"], await Names(perUser));
        Assert.Equal(["devices", "users"], await Names(perUser, DashboardCatalog.New("not-encrypted")));
    }
}

/// <summary>The page behind a link, through the whole application.</summary>
[Collection("pipeline")]
public sealed class DashboardLinkTests
{
    private sealed class Host(string connectionString) : WebApplicationFactory<Program>
    {
        private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("DataProtection:KeyDirectory", _keys);
            builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
            builder.ConfigureTestServices(s => s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService))));
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Directory.Delete(_keys, recursive: true);
        }

        public HttpClient Browser(string scheme = "https") => CreateClient(new() { BaseAddress = new Uri(scheme + "://localhost"), AllowAutoRedirect = false });
        public DashboardService Dashboards => Services.GetRequiredService<DashboardService>();
        public DashboardLinkService Links => Services.GetRequiredService<DashboardLinkService>();
    }

    private static async Task<Host> StartAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        return new Host(db.Database.GetConnectionString()!);
    }

    /// <summary>Everything of an answer that somebody without a token could learn something from.</summary>
    private static async Task<string> AllOfAsync(HttpResponseMessage r) =>
        $"{(int)r.StatusCode}\n{string.Join("\n", r.Headers.Concat(r.Content.Headers).Where(h => h.Key != "Date").OrderBy(h => h.Key).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"))}\n\n{await r.Content.ReadAsStringAsync()}";

    [Fact]
    public async Task Without_a_valid_token_there_is_the_same_nothing()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var host = await StartAsync(p);
        using var browser = host.Browser();
        var id = await host.Dashboards.CreateAsync("Office <b>", DashboardCatalog.Config("infrastructure"), "test");
        var empty = await host.Dashboards.CreateAsync("Gone", DashboardCatalog.Config("empty"), "test");
        async Task<string> Link(string name, Guid dashboard) => await host.Links.CreateAsync(new DashboardLinkOptions(name, [dashboard], 30, false, DateTimeOffset.UtcNow.AddDays(1)), "test");
        string valid = await Link("Valid", id), revoked = await Link("Revoked", id), expired = await Link("Expired", id), deleted = await Link("Deleted", empty);
        await host.Links.RevokeAsync((await host.Links.ListAsync()).Single(l => l.Name == "Revoked").Id, "test");
        await p.QueryAsync(db => db.DashboardLinks.Where(l => l.Name == "Expired").ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await host.Dashboards.DeleteAsync(empty, "test");

        var ok = await browser.GetAsync($"/view?key={valid}");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var nothing = await browser.GetAsync("/view");
        Assert.Equal((HttpStatusCode.NotFound, ""), (nothing.StatusCode, await nothing.Content.ReadAsStringAsync()));
        var same = await AllOfAsync(nothing);
        foreach (var key in new[] { "", "x", valid[..^1] + (valid[^1] == 'A' ? 'B' : 'A'), valid[..13], revoked, expired, deleted, "%3Cscript%3E", "tfd__", id.ToString() })
            Assert.Equal(same, await AllOfAsync(await browser.GetAsync($"/view?key={key}&n=1")));
        Assert.Equal(same, await AllOfAsync(await browser.GetAsync("/view?n=abc&stay=x")));
        // Over plain HTTP too, also with a valid token and not as a redirect.
        using var plain = host.Browser("http");
        foreach (var address in new[] { "/view", $"/view?key={valid}" })
        {
            var r = await plain.GetAsync(address);
            Assert.Equal((HttpStatusCode.NotFound, ""), (r.StatusCode, await r.Content.ReadAsStringAsync()));
            Assert.Null(r.Headers.Location);
        }
        // The token opens this page and nothing else.
        foreach (var other in new[] { "/dashboards", $"/dashboards/{id}", "/inventory", "/odata/v1/Devices", "/api/v1/devices" })
            Assert.NotEqual(HttpStatusCode.OK, (await browser.GetAsync($"{other}?key={valid}")).StatusCode);
    }

    [Fact]
    public async Task A_link_shows_its_dashboards_in_their_order_and_no_other()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var host = await StartAsync(p);
        using var browser = host.Browser();
        var a = await host.Dashboards.CreateAsync("Alpha <i>", DashboardCatalog.Config("security"), "test");
        var b = await host.Dashboards.CreateAsync("Beta", DashboardCatalog.Config("operations"), "test");
        await host.Dashboards.CreateAsync("Secret", DashboardCatalog.Config("software"), "test");
        var token = await host.Links.CreateAsync(new DashboardLinkOptions("TV", [b, a], 45, true, null), "test");

        async Task<string> Page(string more = "")
        {
            var r = await browser.GetAsync($"/view?key={token}{more}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return await r.Content.ReadAsStringAsync();
        }
        static string Heading(string html) => WebUtility.HtmlDecode(Regex.Match(html, "<h1>(.*?)</h1>").Groups[1].Value);
        var first = await Page();
        Assert.Equal("Beta", Heading(first));
        Assert.Contains("data-number=\"1\" data-count=\"2\" data-seconds=\"45\" data-stay=\"0\"", first);
        Assert.Contains("data-theme=\"dark\"", first);
        Assert.Contains("Open alerts by type", first);
        var second = await Page("&n=2&stay=1");
        Assert.Equal("Alpha <i>", Heading(second));
        Assert.DoesNotContain("Alpha <i>", second); // as text, not as markup
        Assert.Contains("data-stay=\"1\"", second);
        // A number that is not there is the first, never another dashboard.
        foreach (var n in new[] { "0", "3", "-1", "x", "99999999999999" }) Assert.Equal("Beta", Heading(await Page("&n=" + n)));
        Assert.DoesNotContain("Secret", first + second);

        // The page has no way into TopFeed, and the browser may run nothing but TopFeed's own script.
        var response = await browser.GetAsync($"/view?key={token}");
        Assert.Equal("default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        foreach (var html in new[] { first, second })
        {
            Assert.DoesNotMatch("\\sstyle=|\\son[a-z]+=|<style|<form|<iframe", html);
            Assert.Matches("^/dashboard\\.js\\?v=", Assert.Single(Regex.Matches(html, "<script[^>]*src=\"([^\"]*)\"")).Groups[1].Value);
            Assert.All(Regex.Matches(html, "<a [^>]*href=\"([^\"]*)\"").Select(m => m.Groups[1].Value), h => Assert.StartsWith("/view?key=", h));
        }
        foreach (var file in new[] { "/dashboard.css", "/dashboard.js" }) Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(file)).StatusCode);

        // A change of the link reaches the screen without a new address, and a deleted dashboard is left out.
        var link = Assert.Single(await host.Links.ListAsync());
        Assert.NotNull(link.LastUsedAt);
        await host.Links.ChangeAsync(link.Id, new DashboardLinkOptions("TV", [a, b], 5, false, null), "test");
        var changed = await Page();
        Assert.Equal("Alpha <i>", Heading(changed));
        Assert.Contains($"data-seconds=\"{DashboardLinkService.MinSeconds}\"", changed);
        await host.Dashboards.DeleteAsync(a, "test");
        Assert.Equal("Beta", Heading(await Page()));
    }

    [Fact]
    public async Task The_token_is_stored_nowhere()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await StartAsync(p);
        var id = await host.Dashboards.CreateAsync("Office", DashboardCatalog.Config("infrastructure"), "test");
        var token = await host.Links.CreateAsync(new DashboardLinkOptions("TV", [id], 30, false, null), "test");
        Assert.True(token.Split('_', 3)[2].Length >= 43); // 256 bits
        using var browser = host.Browser();
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/view?key={token}")).StatusCode);
        var link = Assert.Single(await host.Links.ListAsync());
        await host.Links.ChangeAsync(link.Id, new DashboardLinkOptions("TV 2", [id], 60, true, null), "test");
        await host.Links.RevokeAsync(link.Id, "test");
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var audit = await db.ConfigAudit.AsNoTracking().Where(a => a.Area == "dashboard_link").OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(3, audit.Count);
        Assert.All(audit, a => Assert.DoesNotContain(token.Split('_', 3)[2], $"{a.Key} {a.OldValue} {a.NewValue}"));
        Assert.DoesNotContain(token.Split('_', 3)[2], $"{link.TokenHash} {link.Prefix} {link.Name}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Links.ChangeAsync(link.Id, new DashboardLinkOptions("TV", [id], 30, false, null), "test"));
        foreach (var wrong in new[] { new DashboardLinkOptions(" ", [id], 30, false, null), new DashboardLinkOptions("TV", [], 30, false, null), new DashboardLinkOptions("TV", [id], 30, false, DateTimeOffset.UtcNow.AddDays(-1)) })
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Links.CreateAsync(wrong, "test"));
    }
}
