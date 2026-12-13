using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Topdesk.Tests;

public class FakeTopdeskClientTests
{
    private static readonly FakeFleet Fleet = FakeFleet.Create(42, 120, new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
    private static readonly string[] HardwareTemplates =
        [FakeTopdeskClient.ComputerTemplateId, FakeTopdeskClient.ServerTemplateId, FakeTopdeskClient.PhoneTemplateId, FakeTopdeskClient.TabletTemplateId];

    private static async Task<List<TopdeskAsset>> All(ITopdeskClient c, params string[] templates)
    {
        var list = new List<TopdeskAsset>();
        await foreach (var a in c.GetAssetsAsync(templates.Length > 0 ? templates : HardwareTemplates, null, CancellationToken.None)) list.Add(a);
        return list;
    }

    [Fact]
    public async Task Seeds_only_devices_in_TOPdesk_with_template_mapping()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var assets = await All(fake);

        Assert.Equal(Fleet.Devices.Count(d => d.InTopdesk), assets.Count);
        foreach (var d in Fleet.Devices)
        {
            var a = assets.SingleOrDefault(x => x.Id == FakeTopdeskClient.AssetIdFor(d.Index));
            if (!d.InTopdesk) { Assert.Null(a); continue; }
            Assert.NotNull(a);
            var expected = d.Kind switch
            {
                FakeKind.Notebook or FakeKind.Desktop => "Computer",
                FakeKind.Phone => "Phone",
                FakeKind.Tablet => "Tablet",
                _ => "Server",
            };
            Assert.Equal(expected, a.TemplateName);
        }

        var templates = await fake.GetTemplatesAsync(CancellationToken.None);
        Assert.Equal(["Computer", "Notebook", "Server", "Phone", "Tablet", "Software"], templates.Select(t => t.Name));
        var sw = templates.Single(t => t.Name == "Software");
        Assert.Equal("grid", sw.Fields.Single(f => f.Id == FakeTopdeskClient.InstalledOnGridField).Type);
    }

    [Fact]
    public async Task Seed_contains_status_archive_and_data_quality_gaps()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var assets = await All(fake);

        var archived = assets.Single(a => a.Id == FakeTopdeskClient.AssetIdFor(5));
        Assert.True(archived.Archived);
        Assert.Equal("archived", archived.Status);
        Assert.Equal("in use", assets.Single(a => a.Id == FakeTopdeskClient.AssetIdFor(0)).Status);

        Assert.True(assets.Count(a => a.Fields.GetValueOrDefault("serial") is null) >= 3);
        Assert.Single(assets, a => a.Fields["ignore_dynamic_sync"] == "true");
        var edited = assets.Single(a => a.Id == FakeTopdeskClient.AssetIdFor(14));
        Assert.NotEqual(Fleet.Devices[14].Model, edited.Fields["model"]);

        var vm = assets.First(a => a.Fields.GetValueOrDefault("server_type") == "virtual");
        Assert.Equal("os", vm.Fields["server_role"]);
        Assert.Contains(assets, a => a.Fields.GetValueOrDefault("server_role") == "hypervisor");
        Assert.Equal("notebook", assets.Single(a => a.Id == FakeTopdeskClient.AssetIdFor(1)).Fields["form_factor"]);
    }

    [Fact]
    public async Task Seeds_some_hypervisor_links()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var hosts = Fleet.Devices.Where(d => d.Kind == FakeKind.Hypervisor).ToList();
        var linked = 0;
        foreach (var h in hosts) linked += (await fake.GetLinkedChildrenAsync(FakeTopdeskClient.AssetIdFor(h.Index), CancellationToken.None)).Count;
        var vms = Fleet.Devices.Count(d => d.Kind == FakeKind.VirtualServer && d.InTopdesk);
        Assert.InRange(linked, 1, vms - 1);
    }

    [Fact]
    public async Task Writes_change_state_and_are_recorded()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var id = FakeTopdeskClient.AssetIdFor(0);
        var ct = CancellationToken.None;

        await fake.UpdateAssetAsync(id, new Dictionary<string, string?> { ["model"] = "New model" }, ct);
        Assert.Equal("New model", (await fake.GetAssetAsync(id, ct))!.Fields["model"]);

        var sw = await fake.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "7-Zip 24.08",
            new Dictionary<string, string?> { ["product"] = "7-Zip", ["version"] = "24.08" }, ct);
        await fake.SetGridAsync(sw, FakeTopdeskClient.InstalledOnGridField, [new Dictionary<string, string?> { ["device"] = "NB-1000" }], null, ct);
        Assert.Single(fake.GetGrid(sw, FakeTopdeskClient.InstalledOnGridField));

        await fake.SetStatusAsync(id, "archived", ct);
        Assert.True((await fake.GetAssetAsync(id, ct))!.Archived);

        var host = FakeTopdeskClient.AssetIdFor(Fleet.Devices.First(d => d.Kind == FakeKind.Hypervisor).Index);
        await fake.LinkAsync(host, id, ct);
        await fake.LinkAsync(host, id, ct); // idempotent: no second write
        await fake.UnlinkAsync(host, id, ct);
        var incident = await fake.CreateIncidentAsync(new TopdeskIncidentRequest("brief", "req", null, "cat", null), ct);

        var writes = fake.Writes;
        Assert.Equal(["update", "create", "grid", "status", "link", "unlink", "incident"], writes.Select(w => w.Kind));
        Assert.Equal(id, writes[0].Target);
        Assert.Equal("New model", writes[0].Payload["model"]);
        Assert.Equal("in use", writes[3].Payload["before"]);
        Assert.Equal(incident, writes[^1].Target);
        Assert.All(writes, w => Assert.NotEqual(default, w.At));
    }

    [Fact]
    public async Task Invalid_writes_fail_like_the_real_API()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var ct = CancellationToken.None;
        await Assert.ThrowsAsync<TopdeskApiException>(() => fake.UpdateAssetAsync("nope", new Dictionary<string, string?> { ["model"] = "x" }, ct));
        await Assert.ThrowsAsync<TopdeskApiException>(() =>
            fake.UpdateAssetAsync(FakeTopdeskClient.AssetIdFor(0), new Dictionary<string, string?> { ["Model"] = "x" }, ct));
        await Assert.ThrowsAsync<TopdeskApiException>(() => fake.CreateAssetAsync("tpl-unknown", "x", new Dictionary<string, string?>(), ct));
        await Assert.ThrowsAsync<TopdeskApiException>(() => fake.SetGridAsync(FakeTopdeskClient.AssetIdFor(0), "model", [], null, ct));
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Modified_since_filters_and_reset_restores_seed()
    {
        var fake = new FakeTopdeskClient(Fleet);
        var all = await All(fake);
        var since = Fleet.Now.AddDays(-10);
        var recent = new List<TopdeskAsset>();
        await foreach (var a in fake.GetAssetsAsync(HardwareTemplates, since, CancellationToken.None)) recent.Add(a);
        Assert.InRange(recent.Count, 1, all.Count - 1);
        Assert.All(recent, a => Assert.True(a.ModifiedAt >= since));

        await fake.UpdateAssetAsync(FakeTopdeskClient.AssetIdFor(0), new Dictionary<string, string?> { ["model"] = "x" }, CancellationToken.None);
        fake.Reset();
        Assert.Empty(fake.Writes);
        Assert.Equal(Fleet.Devices[0].Model, (await fake.GetAssetAsync(FakeTopdeskClient.AssetIdFor(0), CancellationToken.None))!.Fields["model"]);
    }

    [Fact]
    public async Task Concurrent_writes_are_thread_safe()
    {
        var fake = new FakeTopdeskClient(Fleet);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
            fake.UpdateAssetAsync(FakeTopdeskClient.AssetIdFor(20 + i % 50), new Dictionary<string, string?> { ["cpu"] = $"cpu{i}" }, CancellationToken.None))));
        Assert.Equal(100, fake.Writes.Count);
    }

    [Fact]
    public void Shared_instance_is_process_wide() => Assert.Same(FakeTopdeskClient.Shared, FakeTopdeskClient.Shared);
}
