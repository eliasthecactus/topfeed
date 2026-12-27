using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.TenableOt;

namespace TopFeed.Sources.Tests;

public class TenableOtAdapterTests
{
    private static IntegrationConfig Config(string assets = "", string modules = "") => new()
    {
        Id = "ot", Type = IntegrationType.TenableOt, Name = "OT",
        Settings = new Dictionary<string, string> { ["baseUrl"] = "https://ot.example.test", ["assets"] = assets, ["includeModules"] = modules },
        Secrets = new Dictionary<string, string> { ["apiKey"] = "topsecret" },
    };

    private static TenableOtAdapter Adapter(HttpMessageHandler h) => new(new FakeHttpClientFactory(h), NullLogger<TenableOtAdapter>.Instance);

    private const string Page1 = """
        { "data": { "assets": { "totalCount": 6, "pageInfo": { "hasNextPage": true, "endCursor": "cur-1" }, "nodes": [
          { "id": "a1", "name": "PLC #12", "type": "Plc", "category": "ControllersCategory", "vendor": "Siemens", "model": null, "family": "S7-1500", "serial": "S C-X4U421302020",
            "os": null, "firmwareVersion": "2.9.4", "description": "Turbine\n1", "location": "Hall A", "purdueLevel": "Level1", "criticality": "HighCriticality", "risk": { "totalRisk": 72.6 }, "lastSeen": "2026-12-09T10:00:00Z",
            "ips": { "nodes": ["fe80::1", "10.90.1.20", "10.90.1.3"] },
            "networkInterfaces": { "nodes": [ { "mac": "28:63:36:AA:BB:CC", "ips": { "nodes": [ { "ip": "10.90.1.20" } ] } }, { "mac": null, "ips": { "nodes": [] } } ] } },
          { "id": "a2", "name": "10.90.1.50", "type": "Unknown", "category": "NetworkAssetsCategory", "purdueLevel": "UnknownLevel", "criticality": "NoneCriticality", "risk": { "totalRisk": -1 },
            "ips": { "nodes": ["10.90.1.50"] }, "networkInterfaces": { "nodes": [] } },
          { "id": "a3", "name": "Rack 1 PS", "type": "PowerSupply", "category": "ControllersCategory" } ] } } }
        """;
    private const string Page2 = """
        { "data": { "assets": { "totalCount": 6, "pageInfo": { "hasNextPage": false, "endCursor": "cur-2" }, "nodes": [
          { "id": "a4", "name": "SW-OT-01", "type": "IndustrialSwitch", "category": "NetworkAssetsCategory", "vendor": "Cisco", "os": "IOS 15.2" },
          { "id": "a5", "name": "ENG-01", "type": "Eng", "category": "NetworkAssetsCategory", "os": "Windows 10", "ips": { "nodes": ["10.90.2.5"] } },
          { "id": "a6", "name": "CAM-1", "type": "SomethingNew", "category": "IotCategory" } ] } } }
        """;

    private static FakeHandler Handler() => new FakeHandler().On("POST", "/graphql", req =>
    {
        var body = req.Content!.ReadAsStringAsync().Result;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.Contains("cur-1") ? Page2 : Page1) };
    });

    [Fact]
    public async Task Fetch_pages_and_maps_assets()
    {
        var h = Handler();
        var result = await Adapter(h).FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(["a1", "a2", "a4", "a5", "a6"], result.Records.Select(r => r.RecordId).Order()); // without the power supply
        Assert.Equal(2, h.Requests.Count);
        Assert.All(h.Requests, r => Assert.Equal("key=topsecret", Assert.Single(r.Headers.GetValues("X-APIKeys"))));
        using var sent = JsonDocument.Parse(h.Bodies[0]);
        Assert.StartsWith("query", sent.RootElement.GetProperty("query").GetString());
        Assert.Equal("hidden", sent.RootElement.GetProperty("variables").GetProperty("filter").GetProperty("field").GetString());

        var plc = result.Records.Single(r => r.RecordId == "a1");
        Assert.Equal((SourceKind.TenableOt, "S C-X4U421302020", "Siemens", "PLC #12"), (plc.Source, plc.Ids.Serial, plc.Ids.Manufacturer, plc.Ids.Hostname));
        Assert.Equal("S7-1500", plc.Field(FieldKeys.Model));
        Assert.Equal("2.9.4", plc.Field(FieldKeys.FirmwareVersion));
        Assert.Equal("1", plc.Field(FieldKeys.PurdueLevel));
        Assert.Equal("high", plc.Field(FieldKeys.Criticality));
        Assert.Equal("73", plc.Field(FieldKeys.RiskScore));
        Assert.Equal("Turbine 1", plc.Field(FieldKeys.Description));
        Assert.Equal("10.90.1.3", plc.Field(FieldKeys.IpAddress)); // always the same one, whatever the order of the answer
        Assert.Equal("28:63:36:AA:BB:CC", Assert.Single(plc.Adapters).Mac);
        Assert.Equal(DeviceType.Ot, DeviceClassifier.Classify(plc).Type);

        var unnamed = result.Records.Single(r => r.RecordId == "a2");
        Assert.Null(unnamed.Ids.Hostname);
        Assert.Null(unnamed.Field(FieldKeys.PurdueLevel));
        Assert.Null(unnamed.Field(FieldKeys.Criticality));
        Assert.Null(unnamed.Field(FieldKeys.RiskScore)); // -1: Tenable has no score

        var sw = result.Records.Single(r => r.RecordId == "a4");
        Assert.Equal("Cisco IOS 15.2", sw.Field(FieldKeys.OsName));
        Assert.Equal(DeviceType.Network, DeviceClassifier.Classify(sw).Type); // not a phone
        var eng = result.Records.Single(r => r.RecordId == "a5");
        Assert.Equal(DeviceType.Computer, DeviceClassifier.Classify(eng).Type);
        Assert.Null(eng.Field(FieldKeys.IpAddress));
        Assert.Equal(DeviceType.Iot, DeviceClassifier.Classify(result.Records.Single(r => r.RecordId == "a6")).Type);
    }

    [Fact]
    public async Task Options_choose_what_is_read()
    {
        Assert.Equal(["a1", "a6"], (await Adapter(Handler()).FetchAsync(Config(assets: "ot"), CancellationToken.None)).Records.Select(r => r.RecordId).Order());
        Assert.Contains((await Adapter(Handler()).FetchAsync(Config(modules: "true"), CancellationToken.None)).Records, r => r.RecordId == "a3");
    }

    [Theory]
    [InlineData("""{ "errors": [ { "message": "Cannot query field \"purdueLevel\"" } ], "data": null }""", "purdueLevel")]
    [InlineData("""{ "data": {} }""", "no assets")]
    [InlineData("""{ "data": { "assets": { "nodes": [], "pageInfo": { "hasNextPage": true, "endCursor": null } } } }""", "to its end")]
    public async Task An_answer_that_is_not_the_whole_list_fails(string json, string message)
    {
        var ex = await Assert.ThrowsAsync<SourceApiException>(() => Adapter(new FakeHandler().Json("POST", "/graphql", json)).FetchAsync(Config(), CancellationToken.None));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task Test_connection_counts_assets_and_explains_a_refused_key()
    {
        var ok = await Adapter(new FakeHandler().Json("POST", "/graphql", """{ "data": { "assets": { "totalCount": 7, "nodes": [] } } }""")).TestAsync(Config(), CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Contains("7 assets", ok.Message);
        var bad = await Adapter(new FakeHandler().Status("POST", "/graphql", HttpStatusCode.Forbidden)).TestAsync(Config(), CancellationToken.None);
        Assert.False(bad.Ok);
        Assert.DoesNotContain("topsecret", bad.Message);
    }
}
