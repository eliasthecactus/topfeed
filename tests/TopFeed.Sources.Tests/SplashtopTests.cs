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

    [Fact]
    public void The_addresses_belong_to_the_adapter_only_when_there_is_just_one()
    {
        SourceRecord Map(string macs) => SplashtopMapper.Map("st", new Dictionary<string, string?> { ["uuid"] = "u1", ["host_name"] = "PC-1", ["mac_addresses"] = macs, ["private_ip_addresses"] = "10.0.0.9,10.0.0.5" }, DateTimeOffset.UtcNow)!;
        var one = Map("00:11:22:33:44:55");
        Assert.Equal(["10.0.0.9", "10.0.0.5"], one.Adapters.Single().IpAddresses!);
        Assert.Null(one.Field(FieldKeys.PrivateIpAddresses));
        Assert.Equal("10.0.0.5, 10.0.0.9", Map("00:11:22:33:44:55,00:11:22:33:44:56").Field(FieldKeys.PrivateIpAddresses));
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
        Assert.All(pc.Adapters, a => Assert.Null(a.IpAddresses)); // the gateway does not say which adapter has it
        Assert.Equal("10.0.0.5", pc.Field(FieldKeys.PrivateIpAddresses));
        var nb = result.Records.Single(r => r.RecordId == "b1b2c3d4e5f60718");
        Assert.Null(nb.Ids.Serial);
        Assert.Null(nb.LastSeen);
        Assert.Null(nb.Field(FieldKeys.OsName)); // the platform is the family, not a name
        Assert.Equal("MacOs", nb.Field(FieldKeys.OsFamily));
    }

    [Theory]
    // As the web console shows a Windows computer: the board's serial next to the device's, no model but a product number.
    [InlineData("""{ "manufacturer": "LENOVO", "model": "", "product": "21XX0000MZ", "motherboard": { "serial_number": "BOARD00001", "bios_serial_number": "PF000001" }, "drive": [ { "serial_number": "DISK00001" } ] }""", "PF000001", "21XX0000MZ")]
    [InlineData("""{ "motherboard": [ { "Serial Number": "BOARD00001", "BIOS Serial Number": "PF000001" } ] }""", "PF000001", null)]
    [InlineData("""{ "serial_number": "BOARD00001", "bios": { "serialNumber": "PF000001" } }""", "PF000001", null)]
    [InlineData("""{ "model": "Mac", "serial_number": "C02000001" }""", "C02000001", "Mac")] // Splashtop's documented example
    [InlineData("""{ "serial_number": "PF000001", "biosSerialNumber": "To be filled by O.E.M." }""", "PF000001", null)]
    [InlineData("""{ "motherboard": { "serial_number": "BOARD00001" }, "memory": { "modules": [ { "serial_number": "RAM000001" } ] } }""", null, null)]
    [InlineData("""{ "serial_number": "BOARD00001", "motherboard": { "serial_number": "BOARD00001" } }""", null, null)]
    public async Task Gateway_serial_is_the_one_of_the_device_never_of_the_board_or_a_part(string hardware, string? serial, string? model)
    {
        var handler = new FakeHandler()
            .Json("POST", "/api/oauth/v1/token", Token)
            .Json("GET", "/api/open/v1/computers", List)
            .Json("POST", "/api/open/v1/computers/inventory", $$"""{ "result": 40200, "data": [ { "id": 1002, "hardware": {{hardware}}, "software": [ { "name": "x", "serial_number": "SOFT000001" } ] } ] }""");
        var pc = (await Adapter(handler).FetchAsync(Gateway(), CancellationToken.None)).Records.Single(r => r.RecordId == "a1b2c3d4e5f60718");
        Assert.Equal(serial, pc.Ids.Serial);
        Assert.Equal(model, pc.Field(FieldKeys.Model));

        var test = await Adapter(handler).TestAsync(Gateway(), CancellationToken.None);
        Assert.True(test.Ok);
        Assert.Contains($"Inventory of 1 of the first 2 computers read. With serial number: {(serial is null ? 0 : 1)}, processor: 0, memory: 0, disk: 0.", test.Message);
        Assert.Contains("Fields the gateway sent: hardware.", test.Message);
        Assert.DoesNotContain("00001", test.Message); // names of fields only, no values
    }

    [Theory]
    [InlineData("2026-12-01 08:00:00 +0100", true)]
    [InlineData("2026-03-04 08:55:04 +0100", false)] // nine months old: hardware yes, but not who used it and which build it had
    [InlineData("", false)]
    public void Inventory_hardware_is_read_and_changing_values_only_when_recent(string updated, bool recent)
    {
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var row = Read($$"""
            { "id": 1, "updated_at": "{{updated}}", "os_build": "26200",
              "system": { "operating_system": "Microsoft Windows 11 Enterprise 64-Bit (10.0.26200)", "domain": "corp.example.ch", "last_logon_user": "CORP\\user1" },
              "hardware": { "manufacturer": "LENOVO", "model": "", "product": "21XX0000MZ",
                "processor": [ { "type": "Intel Core Ultra 5", "number_of_cores": 12, "number_of_logical_processors": 14 } ],
                "memory": { "modules": [ { "size": "8192 MB" }, { "size": "8192 MB" } ], "size": "16384 MB" },
                "drive": [ { "name": "SSD", "capacity": "512 GB", "type": "SSD" }, { "name": "Stick", "capacity": "64 GB", "type": "USB" } ],
                "partition": [ { "drive": "SSD", "capacity": "475 GB" } ] },
              "software": [ { "name": "App", "version": "1" } ] }
            """);
        var r = SplashtopMapper.Map("st", row, now)!;

        Assert.Equal(("21XX0000MZ", "Microsoft Windows 11 Enterprise", "corp.example.ch"), (r.Field(FieldKeys.Model), r.Field(FieldKeys.OsName), r.Field(FieldKeys.Domain)));
        Assert.Equal(("Intel Core Ultra 5", "12", "16384", "512"), (r.Field(FieldKeys.Cpu), r.Field(FieldKeys.CpuCores), r.Field(FieldKeys.RamMb), r.Field(FieldKeys.DiskTotalGb)));
        Assert.Equal(recent ? ("CORP\\user1", "10.0.26200", "26200") : (null, null, null), (r.Field(FieldKeys.LastLoggedOnUser), r.Field(FieldKeys.OsVersion), r.Field(FieldKeys.OsBuild)));
        Assert.Equal([new Drive("Drive 1", "SSD", "SSD", 512)], r.Drives!);
        Assert.Null(r.Software);
        Assert.Equal(updated.Length == 0 ? null : DateTimeOffset.Parse(updated, System.Globalization.CultureInfo.InvariantCulture), r.LastSeen); // offline: when it last reported
        row["status"] = "connected";
        Assert.Equal(now, SplashtopMapper.Map("st", row, now)!.LastSeen);
        Assert.Equal(updated.Length == 0 ? null : DateTimeOffset.Parse(updated, System.Globalization.CultureInfo.InvariantCulture), r.Fields[FieldKeys.Cpu].SourceUpdatedAt);
    }

    [Theory]
    [InlineData("""{ "system": { "domain": "/Platform SSO" } }""")]
    [InlineData("""{ "system": { "domain": "WORKGROUP" } }""")]
    [InlineData("""{ "hardware": { "memory": { "size": "n/a" }, "drive": [ { "capacity": "lots" } ], "processor": null } }""")]
    public void Unusable_inventory_values_are_left_out(string json)
    {
        var r = SplashtopMapper.Map("st", Read(json), DateTimeOffset.UnixEpoch)!;
        Assert.Equal(["hostname"], r.Fields.Keys);
    }

    [Fact]
    public void Drives_keep_their_number_when_the_gateway_lists_them_in_another_order()
    {
        const string big = """{ "model": "ST2000", "capacity": "2 TB", "type": "HDD" }""", small = """{ "name": "PM9A1", "size": "512 GB", "bus_type": "NVMe", "type": "SSD" }""";
        foreach (var list in new[] { $"{big}, {small}", $"{small}, {big}" })
        {
            var r = SplashtopMapper.Map("st", Read($$"""{ "hardware": { "drive": [ {{list}} ] } }"""), DateTimeOffset.UnixEpoch)!;
            Assert.Equal([new Drive("Drive 1", "ST2000", "HDD", 2000), new Drive("Drive 2", "PM9A1", "NVMe", 512)], r.Drives!);
            Assert.Equal("2512", r.Field(FieldKeys.DiskTotalGb));
        }
    }

    private static Dictionary<string, string?> Read(string json)
    {
        var row = new Dictionary<string, string?> { ["uuid"] = "u1", ["host_name"] = "NB-1" };
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        SplashtopMapper.PutInventory(row, SplashtopInventory.Read(doc.RootElement));
        return row;
    }

    [Fact]
    public async Task Gateway_test_says_when_no_inventory_was_collected()
    {
        var handler = new FakeHandler().Json("POST", "/api/oauth/v1/token", Token).Json("GET", "/api/open/v1/computers", List)
            .Json("POST", "/api/open/v1/computers/inventory", """{ "result": 40200, "data": [] }""");
        Assert.Contains("holds none of the first 2 computers", (await Adapter(handler).TestAsync(Gateway(), CancellationToken.None)).Message);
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
