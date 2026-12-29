using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.SentinelOne;

namespace TopFeed.Sources.Tests;

public class SentinelOneAdapterTests
{
    private const string Agents = "/web/api/v2.1/agents?limit=500", Apps = "/web/api/v2.1/agents/applications?ids=";

    private static IntegrationConfig Config(bool software = false, string? decommissioned = null) => new()
    {
        Id = "s1", Type = IntegrationType.SentinelOne, Name = "S1",
        Settings = new Dictionary<string, string> { ["baseUrl"] = "https://s1.example.test", ["includeSoftware"] = software.ToString(), ["decommissioned"] = decommissioned ?? "" },
        Secrets = new Dictionary<string, string> { ["apiToken"] = "topsecret" },
    };

    private static SentinelOneAdapter Adapter(FakeHandler h) => new(new FakeHttpClientFactory(h), NullLogger<SentinelOneAdapter>.Instance);

    private static FakeHandler Handler() => new FakeHandler()
        .Json("GET", Agents, """
            { "data": [ { "id": "101", "uuid": "ff819e70af13be381993075eb0ce5f2f", "computerName": "NB-1001", "serialNumber": "PF3ABC12", "modelName": "LENOVO - 21HD",
                "machineType": "laptop", "osName": "Windows 11 Pro", "osType": "windows", "osRevision": "26100", "domain": "CORP", "totalMemory": 16384, "coreCount": 8,
                "lastActiveDate": "2026-12-09T10:00:00.123456Z", "lastLoggedInUserName": "user1", "siteName": "HQ", "isDecommissioned": false, "isUninstalled": false,
                "networkInterfaces": [
                  { "name": "VPN", "physical": "02:00:00:00:00:01", "inet": ["10.8.0.2"], "inet6": [], "gatewayIp": null },
                  { "name": "Ethernet", "physical": "3c:52:82:aa:bb:cc", "inet": ["10.20.0.10"], "inet6": ["fe80::1"], "gatewayIp": "10.20.0.1" } ] } ],
              "pagination": { "nextCursor": "c=2", "totalItems": 3 } }
            """)
        .Json("GET", Agents + "&cursor=c=2", """
            { "data": [ { "id": "102", "computerName": "lx-app", "modelName": "Acme - Box - 9", "osType": "linux", "osName": "Linux", "osRevision": "Ubuntu 24.04 6.8", "domain": "WORKGROUP" },
                        { "id": "103", "computerName": "gone", "isUninstalled": true } ], "pagination": { "nextCursor": null } }
            """)
        .Json("GET", Agents + "&isDecommissioned=true", """
            { "data": [ { "id": "109", "computerName": "NB-OLD", "isDecommissioned": true, "lastActiveDate": "2026-08-01T00:00:00Z" } ], "pagination": { "nextCursor": null } }
            """);

    [Fact]
    public async Task Fetch_pages_and_maps_agents()
    {
        var h = Handler();
        var result = await Adapter(h).FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(["101", "102", "109"], result.Records.Select(r => r.RecordId).Order());
        Assert.All(h.Requests, r => { Assert.Equal(HttpMethod.Get, r.Method); Assert.Equal("ApiToken topsecret", r.Headers.Authorization!.ToString()); });

        var nb = result.Records.Single(r => r.RecordId == "101");
        Assert.Equal((SourceKind.SentinelOne, "PF3ABC12", "LENOVO", "NB-1001"), (nb.Source, nb.Ids.Serial, nb.Ids.Manufacturer, nb.Ids.Hostname));
        Assert.Null(nb.Ids.SmbiosUuid); // the agent's own UUID is not the one of the hardware
        Assert.Equal("21HD", nb.Field(FieldKeys.Model));
        Assert.Equal("26100", nb.Field(FieldKeys.OsBuild));
        Assert.Equal("notebook", nb.Field(FieldKeys.ChassisType));
        Assert.Equal("16384", nb.Field(FieldKeys.RamMb));
        Assert.Equal("10.20.0.10", nb.Field(FieldKeys.IpAddress)); // the adapter with a gateway, not the VPN
        Assert.Null(nb.Field(FieldKeys.LastLoggedOnUser));
        Assert.Equal(2, nb.Adapters.Count);
        Assert.Null(nb.Software);

        var lx = result.Records.Single(r => r.RecordId == "102");
        Assert.Null(lx.Ids.Manufacturer); // an unknown vendor is not guessed
        Assert.Equal("Acme - Box - 9", lx.Field(FieldKeys.Model));
        Assert.Null(lx.Field(FieldKeys.OsBuild));
        Assert.Null(lx.Field(FieldKeys.Domain));

        var old = result.Records.Single(r => r.RecordId == "109");
        Assert.Null(old.Disabled);
        Assert.Equal("decommissioned", old.Field("s1_state"));
    }

    [Fact]
    public async Task Decommissioned_agents_can_be_left_out_and_a_failed_query_for_them_keeps_the_records()
    {
        var h = Handler();
        Assert.Equal(["101", "102"], (await Adapter(h).FetchAsync(Config(decommissioned: "leave_out"), CancellationToken.None)).Records.Select(r => r.RecordId).Order());
        Assert.DoesNotContain(h.Requests, r => r.RequestUri!.Query.Contains("isDecommissioned"));

        var failed = await Adapter(Handler().Status("GET", Agents + "&isDecommissioned=true", HttpStatusCode.BadRequest)).FetchAsync(Config(), CancellationToken.None);
        Assert.False(failed.IsComplete);
        Assert.Equal(2, failed.Records.Count);
        Assert.Single(failed.Warnings!);
    }

    [Fact]
    public async Task A_list_that_repeats_itself_or_an_answer_without_a_list_fails()
    {
        var loop = Handler().Json("GET", Agents + "&cursor=c=2", """{ "data": [], "pagination": { "nextCursor": "c=2" } }""");
        await Assert.ThrowsAsync<SourceApiException>(() => Adapter(loop).FetchAsync(Config(), CancellationToken.None));
        await Assert.ThrowsAsync<SourceApiException>(() => Adapter(Handler().Json("GET", Agents, "{}")).FetchAsync(Config(), CancellationToken.None));
    }

    [Fact]
    public async Task Software_is_read_per_agent_and_one_that_fails_keeps_what_is_known()
    {
        var h = Handler()
            .Json("GET", Apps + "101", """{ "data": [ { "name": "7-Zip", "version": "24.08", "publisher": "Igor Pavlov", "installedDate": "2026-11-03T07:44:25Z" }, { "version": "1" } ] }""")
            .Status("GET", Apps + "102", HttpStatusCode.BadRequest);
        var result = await Adapter(h).FetchAsync(Config(software: true), CancellationToken.None);

        Assert.True(result.IsComplete);
        var sw = result.Records.Single(r => r.RecordId == "101").Software!;
        Assert.True(sw.IsComplete);
        Assert.Equal(("7-Zip", "24.08"), (Assert.Single(sw.Items).Name, sw.Items[0].Version));
        Assert.Equal(new DateOnly(2026, 11, 3), sw.Items[0].InstalledOn);
        Assert.Null(result.Records.Single(r => r.RecordId == "102").Software);
        Assert.DoesNotContain(h.Requests, r => r.RequestUri!.Query.Contains("ids=109")); // decommissioned
        Assert.Contains("1 of 2 agents", Assert.Single(result.Warnings!));
    }

    [Fact]
    public async Task Test_connection_counts_agents_and_explains_an_expired_token_without_showing_it()
    {
        var ok = await Adapter(new FakeHandler().Json("GET", "/web/api/v2.1/agents?limit=1", """{ "data": [], "pagination": { "totalItems": 42 } }""")).TestAsync(Config(), CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Contains("42 agents", ok.Message);
        var bad = await Adapter(new FakeHandler().Status("GET", "/web/api/v2.1/agents", HttpStatusCode.Unauthorized)).TestAsync(Config(), CancellationToken.None);
        Assert.False(bad.Ok);
        Assert.Contains("expired", bad.Message);
        Assert.DoesNotContain("topsecret", bad.Message);
    }
}
