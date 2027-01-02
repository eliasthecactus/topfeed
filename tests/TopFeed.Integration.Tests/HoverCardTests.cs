using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Host.Card;
using TopFeed.Host.Jobs;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>An asset and the machine behind it, in the title of a card and wherever a card names another asset.</summary>
public sealed class DeviceLabelTests
{
    [Theory]
    [InlineData("NB-1016", "PC-4711", "NB-1016 (PC-4711)")]
    [InlineData("NB-1016", " PC-4711 ", "NB-1016 (PC-4711)")]
    [InlineData("NB-1016", "nb-1016", "NB-1016")]
    [InlineData("NB-1016", null, "NB-1016")]
    [InlineData("NB-1016", " ", "NB-1016")]
    public void The_machine_stands_in_brackets_unless_it_says_the_same(string asset, string? machine, string text) => Assert.Equal(text, new DeviceLabel(asset, machine).ToString());
}

/// <summary>The cards that open when the mouse rests on a name.</summary>
[Collection("pipeline")]
public sealed class HoverCardTests
{
    private static HoverCardService Cards(Pipeline p) => new(p.DbFactory, p.Services.GetRequiredService<SettingsStore>());

    private static string? Fact(IReadOnlyList<(string Label, string Value)> facts, string label) => facts.Where(f => f.Label == label).Select(f => f.Value).SingleOrDefault();

    private static Dictionary<string, MergedField> Merged(DeviceEntity d) => Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [];

    private static Task<int> SetMergedAsync(Pipeline p, Guid id, Dictionary<string, MergedField> merged) =>
        p.QueryAsync(db => db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.MergedJson, Json.Write(merged))));

    private static Task<List<DeviceEntity>> DevicesAsync(Pipeline p) => p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).OrderBy(d => d.TopdeskName).ToListAsync());

    [Fact]
    public async Task Every_device_has_a_card_that_says_what_its_page_says()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var cards = Cards(p);
        foreach (var d in await DevicesAsync(p))
        {
            var card = (await cards.DeviceAsync(d.Id))!;
            var merged = Merged(d);
            Assert.Equal((d.TopdeskName, d.ActivityState, d.LastSeenAt), (card.Name.Asset, card.Activity, card.LastSeen));
            Assert.Equal(merged.GetValueOrDefault(FieldKeys.PrimaryUser)?.Value, Fact(card.Facts, "Primary user"));
            Assert.All(card.Facts, f => Assert.False(string.IsNullOrWhiteSpace(f.Value), f.Label));
            Assert.Equal(card.Facts.Count, card.Facts.Select(f => f.Label).Distinct().Count());
            if (merged.GetValueOrDefault(FieldKeys.Hostname)?.Value is { } hostname) Assert.Equal(("Hostname", hostname), card.Facts[0]);

            var records = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == d.Id && !r.IsDeleted).ToListAsync());
            Assert.Equal(records.Select(r => r.Source).Distinct().Order(), card.Sources.Select(s => s.Source.ToString()).Order());
            var alerts = await p.QueryAsync(db => db.Alerts.CountAsync(a => a.DeviceId == d.Id && a.Status == "open"));
            Assert.Equal((alerts, Math.Min(alerts, 2)), (card.AlertCount, card.Alerts.Count));

            // And a card for every source of it, which names the device the same way.
            foreach (var s in card.Sources)
            {
                var source = (await cards.SourceAsync(d.Id, s.Source))!;
                Assert.Equal((card.Name, s.Weak), (source.Device, source.Weak));
                Assert.Equal(records.Count(r => r.Source == s.Source.ToString()), source.Records);
            }
        }
    }

    /// <summary>The order: a hostname of a source, the one in TOPdesk, the name of the virtual machine.</summary>
    [Fact]
    public async Task A_machine_without_a_hostname_is_known_by_its_VM_name()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var cards = Cards(p);
        var device = (await DevicesAsync(p)).First(d => Merged(d).ContainsKey(FieldKeys.Hostname) && Merged(d).ContainsKey(FieldKeys.VmName));
        var merged = Merged(device);
        var hostname = merged[FieldKeys.Hostname] with { Value = "srv-by-hostname" };
        var vm = merged[FieldKeys.VmName] with { Value = "Appliance (old)" };

        merged[FieldKeys.Hostname] = hostname;
        merged[FieldKeys.VmName] = vm;
        await SetMergedAsync(p, device.Id, merged);
        var card = (await cards.DeviceAsync(device.Id))!;
        Assert.Equal("srv-by-hostname", card.Name.Also);
        Assert.Equal(("Hostname", "srv-by-hostname"), card.Facts[0]);
        Assert.Null(Fact(card.Facts, "VM name"));

        merged.Remove(FieldKeys.Hostname);
        await SetMergedAsync(p, device.Id, merged);
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskFieldsJson, "{}")));
        card = (await cards.DeviceAsync(device.Id))!;
        Assert.Equal($"{device.TopdeskName} (Appliance (old))", card.Name.ToString());
        Assert.Equal(("VM name", "Appliance (old)"), card.Facts[0]);
        Assert.Null(Fact(card.Facts, "Hostname"));
        var source = card.Sources[0].Source;
        Assert.Equal("Appliance (old)", (await cards.SourceAsync(device.Id, source))!.Device.Also);
    }

    [Fact]
    public async Task A_virtual_machine_names_its_host_with_the_hostname_and_the_host_counts_its_machines()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var cards = Cards(p);
        var relation = await p.QueryAsync(db => db.Relations.AsNoTracking().Where(r => r.ParentDeviceId != null).OrderBy(r => r.ChildDeviceId).FirstAsync());
        var host = (await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == relation.ParentDeviceId)))!;
        var merged = Merged(host);
        merged[FieldKeys.Hostname] = merged[FieldKeys.Hostname] with { Value = "esx-by-hostname" };
        await SetMergedAsync(p, host.Id, merged);

        var machine = (await cards.DeviceAsync(relation.ChildDeviceId))!;
        Assert.StartsWith($"{host.TopdeskName} (esx-by-hostname)", Fact(machine.Facts, "Runs on"), StringComparison.Ordinal);
        Assert.Null(Fact(machine.Facts, "Serial number")); // the one the hypervisor made up
        var count = await p.QueryAsync(db => db.Relations.CountAsync(r => r.ParentDeviceId == host.Id));
        Assert.Equal(count.ToString(), Fact((await cards.DeviceAsync(host.Id))!.Facts, "Virtual machines"));
    }

    [Fact]
    public async Task A_source_says_how_it_is_linked_and_what_it_supplies()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var cards = Cards(p);
        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.MatchMethod == "Serial" && r.Source == "Intune").OrderBy(r => r.RecordId).FirstAsync());
        var card = (await cards.SourceAsync(record.DeviceId!.Value, SourceKind.Intune))!;
        Assert.Equal(("Serial number", record.Hostname, record.Serial, false), (Fact(card.Facts, "Linked by"), Fact(card.Facts, "Hostname there"), Fact(card.Facts, "Serial number there"), card.Weak));

        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsWeakLink, true).SetProperty(r => r.MatchMethod, "HostnameWeak")));
        await SetMergedAsync(p, record.DeviceId.Value, []);
        card = (await cards.SourceAsync(record.DeviceId.Value, SourceKind.Intune))!;
        Assert.Equal((true, "Hostname only", "Nothing, other sources come first"), (card.Weak, Fact(card.Facts, "Linked by"), Fact(card.Facts, "Supplies")));
        Assert.Null(await cards.SourceAsync(record.DeviceId.Value, SourceKind.Topdesk));
    }

    [Fact]
    public async Task Software_counts_like_its_page_and_shows_the_version_under_the_mouse()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var cards = Cards(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        foreach (var id in await db.SoftwareProducts.AsNoTracking().Select(x => x.Id).ToListAsync())
        {
            var (card, page) = ((await cards.SoftwareAsync(id, null))!, (await ProductInstallations.LoadAsync(db, id))!);
            Assert.Equal((page.Product.DisplayName, page.Devices, page.Unlinked, page.Versions.Count(v => v.Devices > 0)), (card.Product, card.Devices, card.Unlinked, card.VersionCount));
            Assert.All(card.Versions, v => Assert.Equal(page.Versions.Single(x => x.Version == v.Version).Devices, v.Devices));
        }

        // Six versions, the last of them on no device any more.
        var now = DateTimeOffset.UtcNow;
        var devices = await db.Devices.AsNoTracking().OrderBy(d => d.TopdeskName).Take(5).Select(d => d.Id).ToListAsync();
        var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|hover tool", DisplayName = "Hover Tool", CreatedAt = now };
        var versions = Enumerable.Range(1, 6).Select(n => new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = $"{n}.0", CreatedAt = now }).ToList();
        db.SoftwareProducts.Add(product);
        db.SoftwareVersions.AddRange(versions);
        for (var v = 0; v < 5; v++)
            db.DeviceSoftware.AddRange(devices.Take(5 - v).Select(d => new DeviceSoftwareEntity { DeviceId = d, VersionId = versions[v].Id, Source = "PushAgent", LastSeenAt = now }));
        await db.SaveChangesAsync();

        var all = (await cards.SoftwareAsync(product.Id, null))!;
        Assert.Equal((5, 5), (all.Devices, all.VersionCount)); // the first device has all five and counts once
        Assert.Equal([("1.0", 5), ("2.0", 4), ("3.0", 3), ("4.0", 2)], all.Versions);
        Assert.Equal(["1.0", "2.0", "3.0", "5.0"], (await cards.SoftwareAsync(product.Id, "5.0"))!.Versions.Select(v => v.Version));
        Assert.Equal(("6.0", 0), (await cards.SoftwareAsync(product.Id, "6.0"))!.Versions[^1]);
        Assert.Null((await cards.SoftwareAsync(product.Id, "7.0"))!.Version);
        Assert.Null(await cards.SoftwareAsync(Guid.CreateVersion7(), null));
    }

    /// <summary>Development signs everybody in, which is how the answer is read here; production does not.</summary>
    private sealed class SignedIn(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("Seed:Demo", "false");
            builder.ConfigureTestServices(s => s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService))));
        }
    }

    [Fact]
    public async Task The_answer_is_for_people_who_are_signed_in_and_shows_values_as_text()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var device = (await DevicesAsync(p)).First(d => Merged(d).ContainsKey(FieldKeys.Hostname) && Merged(d).ContainsKey(FieldKeys.PrimaryUser));
        var merged = Merged(device);
        const string evil = "<img src=x onerror=alert(1)>";
        merged[FieldKeys.PrimaryUser] = merged[FieldKeys.PrimaryUser] with { Value = evil };
        merged[FieldKeys.Hostname] = merged[FieldKeys.Hostname] with { Value = evil };
        await SetMergedAsync(p, device.Id, merged);
        var product = await p.QueryAsync(db => db.SoftwareProducts.Select(x => x.Id).FirstAsync());
        string[] addresses = [$"/hover/device/{device.Id}", $"/hover/source/{device.Id}/{merged[FieldKeys.Hostname].Source}", $"/hover/software/{product}"];

        await using (var host = await AppHost.StartAsync(p))
        using (var browser = host.Browser())
            foreach (var address in addresses)
            {
                var r = await browser.GetAsync(address);
                Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });
                Assert.DoesNotContain(device.TopdeskName, await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

        string connection;
        await using (var db = await p.DbFactory.CreateDbContextAsync()) connection = db.Database.GetConnectionString()!;
        await using var open = new SignedIn(connection);
        using var person = open.CreateClient();
        foreach (var address in addresses)
        {
            var r = await person.GetAsync(address);
            var html = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{address}: {r.StatusCode}");
            Assert.True(r.Headers.CacheControl!.NoStore);
            Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase); // a piece of a page
        }
        Assert.Contains(WebUtility.HtmlEncode(evil), await person.GetStringAsync(addresses[0]), StringComparison.Ordinal);

        foreach (var nothing in new[] { $"/hover/device/{Guid.CreateVersion7()}", $"/hover/source/{device.Id}/Nobody", $"/hover/source/{device.Id}/99", $"/hover/software/{Guid.CreateVersion7()}", "/hover/device/x" })
            Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(nothing)).StatusCode);
    }
}
