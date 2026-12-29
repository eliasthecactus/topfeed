using System.Net;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.CrowdStrike;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

public class CrowdStrikeAdapterTests
{
    private static IntegrationConfig Config(bool software = false, bool zeroTrust = false) => new()
    {
        Id = "falcon", Type = IntegrationType.CrowdStrike, Name = "Falcon",
        Settings = new Dictionary<string, string> { ["baseUrl"] = "api.eu-1.crowdstrike.com", ["clientId"] = "cid", ["includeSoftware"] = software.ToString(), ["includeZeroTrust"] = zeroTrust.ToString() },
        Secrets = new Dictionary<string, string> { ["clientSecret"] = "topsecret" },
    };

    private static FakeHandler Handler() => new FakeHandler()
        .Json("POST", "/oauth2/token", """{ "access_token": "tok-1", "expires_in": 1799, "token_type": "bearer" }""")
        .Json("GET", "/devices/queries/devices-scroll/v1?limit=5000", """
            { "meta": { "pagination": { "offset": "cursor-2", "total": 3 } }, "resources": ["aid1", "aid2"] }
            """)
        .Json("GET", "/devices/queries/devices-scroll/v1?limit=5000&offset=cursor-2", """
            { "meta": { "pagination": { "offset": "cursor-3", "total": 3 } }, "resources": ["aid3"] }
            """)
        .Json("GET", "/devices/queries/devices-hidden/v1", """{ "meta": { "pagination": { "total": 1 } }, "resources": ["aid9"] }""")
        .On("POST", "/devices/entities/devices/v2", req =>
        {
            var body = req.Content!.ReadAsStringAsync().Result;
            var json = body.Contains("aid9")
                ? """{ "resources": [ { "device_id": "aid9", "hostname": "NB-OLD", "last_seen": "2026-10-01T00:00:00Z", "modified_timestamp": "2026-10-02T00:00:00Z" } ] }"""
                : """
                  { "resources": [
                    { "device_id": "aid1", "hostname": "NB-1001", "serial_number": "5CG1234567", "mac_address": "3c-52-82-aa-bb-cc", "local_ip": "10.20.0.10",
                      "last_seen": "2026-12-09T10:00:00Z", "system_manufacturer": "HP", "system_product_name": "HP EliteBook 840 G10",
                      "os_version": "Windows 11", "os_build": "26100", "platform_name": "Windows", "machine_domain": "corp.example.ch",
                      "ou": ["Clients", "Zurich"], "status": "contained" },
                    { "device_id": "aid2", "hostname": "lx-app00", "platform_name": "Linux", "os_version": "Ubuntu 24.04" },
                    { "device_id": "aid3", "hostname": "srv-backup01" } ] }
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        });

    [Theory]
    [InlineData("Clients.example.ch", "ou=notebook,ou=office,dc=clients,dc=example,dc=ch")]
    [InlineData("CORP", "ou=notebook,ou=office")] // a NetBIOS name says nothing about the DNS domain
    [InlineData("", "ou=notebook,ou=office")]
    public void Ou_is_completed_with_the_dns_domain_as_active_directory_gives_it(string domain, string expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse($$"""{ "device_id": "a", "ou": ["Notebook", "Office"], "machine_domain": "{{domain}}" }""");
        Assert.Equal(expected, FalconMapper.Map("cs", doc.RootElement, hidden: false)!.Field(FieldKeys.OuPath));
    }

    [Fact]
    public async Task Fetch_scrolls_maps_and_flags_hidden_hosts()
    {
        var handler = Handler();
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(4, result.Records.Count);
        Assert.All(handler.Requests, r => Assert.Equal("api.eu-1.crowdstrike.com", r.RequestUri!.Host));
        Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath == "/oauth2/token"); // token cached

        var nb = result.Records.Single(r => r.RecordId == "aid1");
        Assert.Equal(SourceKind.CrowdStrike, nb.Source);
        Assert.Equal("aid1", nb.Ids.FalconAid);
        Assert.Equal("5CG1234567", nb.Ids.Serial);
        Assert.Equal("HP", nb.Ids.Manufacturer);
        Assert.Equal("NB-1001", nb.Ids.Hostname);
        Assert.Equal("Windows 11", nb.Field(FieldKeys.OsName));
        Assert.Equal("corp.example.ch", nb.Field(FieldKeys.Domain));
        Assert.Equal("ou=clients,ou=zurich,dc=corp,dc=example,dc=ch", nb.Field(FieldKeys.OuPath));
        Assert.Equal("10.20.0.10", nb.Field(FieldKeys.IpAddress));
        var mac = Assert.Single(nb.Adapters);
        Assert.Equal(AdapterType.Unknown, mac.Type);
        Assert.Null(nb.Disabled); // containment is never a disable signal

        var hidden = result.Records.Single(r => r.RecordId == "aid9");
        Assert.Equal(FalconMapper.HiddenReason, hidden.Disabled!.Reason);
    }

    [Fact]
    public async Task Hidden_query_failure_marks_result_incomplete()
    {
        var handler = Handler().Status("GET", "/devices/queries/devices-hidden/v1", HttpStatusCode.Forbidden);
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Equal(3, result.Records.Count);
    }

    [Fact]
    public async Task Discover_applications_are_grouped_per_aid()
    {
        var handler = Handler()
            .Json("GET", "/discover/combined/applications/v1", """
                { "meta": { "pagination": { "after": "next-1" } }, "resources": [
                  { "id": "a", "name": "Google Chrome", "version": "131.0", "vendor": "Google LLC", "installation_timestamp": "2026-11-03T00:00:00Z", "host": { "aid": "aid1" } } ] }
                """)
            .Json("GET", "/discover/combined/applications/v1?limit=1000&facet=host_info&after=next-1", """
                { "meta": { "pagination": {} }, "resources": [
                  { "id": "b", "name": "7-Zip", "version": "24.08\u0000\u0000", "vendor": "Igor Pavlov", "host": { "aid": "aid1" } } ] }
                """);
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(software: true), CancellationToken.None);

        var sw = result.Records.Single(r => r.RecordId == "aid1").Software!;
        Assert.True(sw.IsComplete);
        Assert.Equal(["Google Chrome", "7-Zip"], sw.Items.Select(i => i.Name));
        Assert.Equal(["131.0", "24.08"], sw.Items.Select(i => i.Version)); // NUL characters after the version are left out
        Assert.Equal([new DateOnly(2026, 11, 3), null], sw.Items.Select(i => i.InstalledOn));   // Falcon does not have it for every application
        Assert.Null(result.Records.Single(r => r.RecordId == "aid2").Software);
    }

    private const string ScoresPath = "/zero-trust-assessment/queries/assessments/v1";

    [Fact]
    public async Task Zero_trust_scores_are_read_page_by_page_and_only_when_switched_on()
    {
        var handler = Handler()
            .Json("GET", ScoresPath, """
                { "meta": { "pagination": { "after": "z-1" } }, "resources": [ { "aid": "aid1", "score": 26 }, { "aid": "not-a-host-here", "score": 90 } ] }
                """)
            .Json("GET", ScoresPath + "?limit=1000&filter=score:>=0&after=z-1", """
                { "meta": { "pagination": {} }, "resources": [ { "aid": "aid3", "score": 100 } ] }
                """);
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var off = await adapter.FetchAsync(Config(), CancellationToken.None);
        Assert.All(off.Records, r => Assert.Null(r.Field(FieldKeys.ZeroTrustScore)));
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath == ScoresPath);

        var on = await adapter.FetchAsync(Config(zeroTrust: true), CancellationToken.None);
        Assert.Equal(["26", null, "100", null], on.Records.OrderBy(r => r.RecordId).Select(r => r.Field(FieldKeys.ZeroTrustScore)));
        Assert.Equal("NB-1001", on.Records.Single(r => r.RecordId == "aid1").Field(FieldKeys.Hostname)); // the other fields stay
        Assert.Empty(on.Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Zero_trust_scores_that_cannot_be_read_keep_the_last_known_ones(bool refused)
    {
        // Refused (the scope is missing), or a list that never ends.
        var handler = refused ? Handler().Status("GET", ScoresPath, HttpStatusCode.Forbidden)
            : Handler().Json("GET", ScoresPath, """{ "meta": { "pagination": { "after": "same" } }, "resources": [ { "aid": "aid1", "score": 26 } ] }""");
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(zeroTrust: true), CancellationToken.None);

        Assert.True(result.IsComplete); // the hosts themselves were read
        Assert.Equal(4, result.Records.Count);
        Assert.All(result.Records, r => { Assert.Null(r.Field(FieldKeys.ZeroTrustScore)); Assert.Equal([FieldKeys.ZeroTrustScore], r.UnreadFields); });
        Assert.Contains("Zero Trust Assessment read", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task Token_failure_reports_status_without_secret()
    {
        var handler = new FakeHandler().Status("POST", "/oauth2/token", HttpStatusCode.Forbidden);
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var test = await adapter.TestAsync(Config(), CancellationToken.None);

        Assert.False(test.Ok);
        Assert.Contains("403", test.Message);
        Assert.DoesNotContain("topsecret", test.Message);
    }
}
