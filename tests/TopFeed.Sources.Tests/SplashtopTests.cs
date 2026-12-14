using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Splashtop;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

public class SplashtopTests
{
    [Fact]
    public async Task Api_pages_and_maps_hostname_os_only()
    {
        var handler = new FakeHandler()
            .Json("GET", "/api/open/v1/teams/42/computers?page=1&per_page=2", """
                { "data": [ { "client_id": "st-1", "name": "NB-1001", "os": "Windows 11", "online": true, "mac": "aa:bb" },
                            { "client_id": "st-2", "name": "NB-1002", "os": "Windows 11", "online": false, "last_online": "2026-12-01T10:00:00Z" } ] }
                """)
            .Json("GET", "/api/open/v1/teams/42/computers?page=2&per_page=2", """{ "data": [ { "client_id": "st-3", "name": "PC-1005" } ] }""");
        var adapter = new SplashtopAdapter(new FakeHttpClientFactory(handler), NullLogger<SplashtopAdapter>.Instance);
        var config = new IntegrationConfig
        {
            Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop",
            Settings = new Dictionary<string, string> { ["teamId"] = "42", ["pageSize"] = "2" },
            Secrets = new Dictionary<string, string> { ["apiToken"] = "tok" },
        };

        var result = await adapter.FetchAsync(config, CancellationToken.None);

        Assert.Equal(3, result.Records.Count);
        var online = result.Records.Single(r => r.RecordId == "st-1");
        Assert.Equal("st-1", online.Ids.SplashtopId);
        Assert.NotNull(online.LastSeen);
        Assert.Empty(online.Adapters);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), result.Records.Single(r => r.RecordId == "st-2").LastSeen);
        Assert.Equal("Bearer tok", handler.Requests[0].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Csv_fallback_is_read()
    {
        var path = Path.Combine(Path.GetTempPath(), $"splashtop-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "Computer Name,Client ID,OS,Status,Last Online\nNB-1001,st-1,Windows 11,Offline,2026-12-01 10:00:00\n\"PC, 2\",st-2,Windows 10,Online,\n");
        try
        {
            var adapter = new SplashtopAdapter(new FakeHttpClientFactory(new FakeHandler()), NullLogger<SplashtopAdapter>.Instance);
            var config = new IntegrationConfig { Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop", Settings = new Dictionary<string, string> { ["csvPath"] = path } };

            var result = await adapter.FetchAsync(config, CancellationToken.None);

            Assert.Equal(2, result.Records.Count);
            Assert.Equal("PC, 2", result.Records.Single(r => r.RecordId == "st-2").Field(FieldKeys.Hostname));
            Assert.Equal("Windows 11", result.Records.Single(r => r.RecordId == "st-1").Field(FieldKeys.OsName));
        }
        finally { File.Delete(path); }
    }

    // ------------------------------------------------------------------ On-Prem gateway

    private const string Token = """{ "token_type": "Bearer", "expires_in": 43200, "access_token": "jwt-1" }""";
    private const string List = """
        { "result": 40200, "data": [
          { "id": 1002, "name": "Reception PC", "host_name": "PC-1002", "status": "connected", "platform": "Windows", "group_id": 0,
            "group_name": "Default Group", "type": "computer", "uuid": "a1b2c3d4e5f60718", "mac_addresses": ["00:11:22:33:44:55", "66:77:88:99:aa:bb"],
            "private_ip_addresses": ["10.0.0.5"] },
          { "id": 1003, "name": "NB-1003", "host_name": "NB-1003", "status": "offline", "platform": "MacOS", "group_id": 0,
            "group_name": "Default Group", "type": "computer", "uuid": "b1b2c3d4e5f60718" } ] }
        """;
    private const string Inventory = """
        { "result": 40200, "data": [
          { "id": 1002, "os_product": "Windows 11 Pro", "os_build": "26100", "system": { "computer_name": "PC-1002", "operating_system": "Windows 11 Pro" },
            "hardware": { "manufacturer": "Dell Inc.", "model": "OptiPlex 7010", "serial_number": "ABC1234" } } ] }
        """;

    private static IntegrationConfig Gateway(bool inventory = true) => new()
    {
        Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop",
        Settings = new Dictionary<string, string> { ["deployment"] = "onprem", ["gatewayUrl"] = "https://splashtop.corp.example.ch", ["clientId"] = "topfeed", ["readInventory"] = inventory ? "true" : "false" },
        Secrets = new Dictionary<string, string> { ["clientSecret"] = "s3cret" },
    };

    private static SplashtopAdapter Adapter(FakeHandler handler) => new(new FakeHttpClientFactory(handler), NullLogger<SplashtopAdapter>.Instance);

    [Fact]
    public async Task Gateway_signs_in_with_the_API_client_and_reads_computers_and_serials()
    {
        var handler = new FakeHandler()
            .Json("POST", "/api/oauth/v1/token", Token)
            .Json("GET", "/api/open/v1/computers", List)
            .Json("POST", "/api/open/v1/computers/inventory", Inventory);

        var result = await Adapter(handler).FetchAsync(Gateway(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Empty(result.Warnings);
        var token = handler.Requests[0];
        Assert.Equal("Basic " + Convert.ToBase64String("topfeed:s3cret"u8.ToArray()), token.Headers.Authorization!.ToString());
        Assert.Equal("grant_type=client_credentials", handler.Bodies[0]);
        Assert.All(handler.Requests.Skip(1), r => Assert.Equal("Bearer jwt-1", r.Headers.Authorization!.ToString()));
        var inventoryBody = System.Text.Json.Nodes.JsonNode.Parse(handler.Bodies[2])!;
        Assert.Equal([1002, 1003], inventoryBody["ids"]!.AsArray().Select(n => n!.GetValue<int>()));

        var pc = result.Records.Single(r => r.RecordId == "a1b2c3d4e5f60718");
        Assert.Equal("PC-1002", pc.Ids.Hostname);
        Assert.Equal("ABC1234", pc.Ids.Serial);
        Assert.Equal("Dell Inc.", pc.Ids.Manufacturer);
        Assert.Equal("OptiPlex 7010", pc.Field(FieldKeys.Model));
        Assert.Equal("Windows 11 Pro", pc.Field(FieldKeys.OsName));
        Assert.NotNull(pc.LastSeen);
        Assert.Equal(["00:11:22:33:44:55", "66:77:88:99:aa:bb"], pc.Adapters.Select(a => a.Mac));
        Assert.Equal(["10.0.0.5"], pc.Adapters[0].IpAddresses!);
        var nb = result.Records.Single(r => r.RecordId == "b1b2c3d4e5f60718");
        Assert.Null(nb.Ids.Serial);
        Assert.Null(nb.LastSeen);
        Assert.Equal("MacOS", nb.Field(FieldKeys.OsName));
    }

    [Fact]
    public async Task Gateway_without_inventory_access_still_reads_the_computers()
    {
        var handler = new FakeHandler()
            .Json("POST", "/api/oauth/v1/token", Token)
            .Json("GET", "/api/open/v1/computers", List)
            .Json("POST", "/api/open/v1/computers/inventory", """{ "result": 40300, "errmsg": "access denied" }""");

        var result = await Adapter(handler).FetchAsync(Gateway(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(2, result.Records.Count);
        Assert.Contains("inventory could not be read", Assert.Single(result.Warnings));
        Assert.All(result.Records, r => Assert.Null(r.Ids.Serial));
    }

    [Fact]
    public async Task Gateway_inventory_can_be_switched_off()
    {
        var handler = new FakeHandler().Json("POST", "/api/oauth/v1/token", Token).Json("GET", "/api/open/v1/computers", List);
        var result = await Adapter(handler).FetchAsync(Gateway(inventory: false), CancellationToken.None);
        Assert.Equal(2, result.Records.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Gateway_errors_are_reported_and_never_an_empty_list()
    {
        var refused = new FakeHandler().Json("POST", "/api/oauth/v1/token", """{ "error": "invalid_client", "error_description": "Client authentication failed" }""", System.Net.HttpStatusCode.BadRequest);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Adapter(refused).FetchAsync(Gateway(), CancellationToken.None));
        Assert.Contains("Client authentication failed", ex.Message);

        var failed = new FakeHandler().Json("POST", "/api/oauth/v1/token", Token).Json("GET", "/api/open/v1/computers", """{ "result": 40500, "errmsg": "license denied" }""");
        ex = await Assert.ThrowsAnyAsync<Exception>(() => Adapter(failed).FetchAsync(Gateway(), CancellationToken.None));
        Assert.Contains("license denied", ex.Message);

        var test = await Adapter(failed).TestAsync(Gateway(), CancellationToken.None);
        Assert.False(test.Ok);
    }

    [Fact]
    public async Task Gateway_list_at_its_maximum_is_marked_incomplete()
    {
        var items = string.Join(",", Enumerable.Range(1, SplashtopAdapter.OnPremListLimit)
            .Select(i => $$"""{ "id": {{i}}, "name": "PC-{{i}}", "status": "offline", "uuid": "u{{i:D16}}" }"""));
        var handler = new FakeHandler().Json("POST", "/api/oauth/v1/token", Token).Json("GET", "/api/open/v1/computers", $$"""{ "result": 40200, "data": [{{items}}] }""");

        var result = await Adapter(handler).FetchAsync(Gateway(inventory: false), CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Equal(SplashtopAdapter.OnPremListLimit, result.Records.Count);
    }
}
