using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.CrowdStrike;
using TopFeed.Infrastructure.Sources.Splashtop;

namespace TopFeed.Sources.Tests;

public class CodeReviewFixTests
{
    [Theory]
    [InlineData("http://api.eu-1.crowdstrike.com")]
    [InlineData("https://user:pass@api.eu-1.crowdstrike.com")]
    [InlineData("https://api.eu-1.crowdstrike.com?x=1")]
    public async Task BaseUri_rejects_insecure_or_malformed_urls(string badUrl)
    {
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(new FakeHandler()), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);
        var config = new IntegrationConfig
        {
            Id = "falcon", Type = IntegrationType.CrowdStrike, Name = "Falcon",
            Settings = new Dictionary<string, string> { ["baseUrl"] = badUrl, ["clientId"] = "cid" },
            Secrets = new Dictionary<string, string> { ["clientSecret"] = "sec" },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.FetchAsync(config, CancellationToken.None));
    }

    [Fact]
    public async Task Splashtop_csv_handles_unquoted_inch_quote_without_merging_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"splashtop-quotes-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path,
            "Computer Name,Client ID,OS,Status,Last Online\n" +
            "Monitor 24\" Kiosk,st-1,Windows 11,Offline,2026-12-01 10:00:00\n" +
            "NB-02,st-2,Windows 11,Offline,2026-12-02 10:00:00\n");
        try
        {
            var adapter = new SplashtopAdapter(new FakeHttpClientFactory(new FakeHandler()), NullLogger<SplashtopAdapter>.Instance);
            var config = new IntegrationConfig { Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop", Settings = new Dictionary<string, string> { ["csvPath"] = path } };

            var result = await adapter.FetchAsync(config, CancellationToken.None);

            Assert.Equal(2, result.Records.Count);
            Assert.Equal("Monitor 24\" Kiosk", result.Records.Single(r => r.RecordId == "st-1").Field(FieldKeys.Hostname));
            Assert.Equal("NB-02", result.Records.Single(r => r.RecordId == "st-2").Field(FieldKeys.Hostname));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Splashtop_api_handles_object_data_metadata_and_stops_on_repeated_pages()
    {
        var handler = new FakeHandler()
            .Json("GET", "/api/open/v1/teams/42/computers?page=1&per_page=1", """
                { "data": { "total": 1 }, "computers": [ { "client_id": "st-1", "name": "NB-1", "online": true } ] }
                """)
            .Json("GET", "/api/open/v1/teams/42/computers?page=2&per_page=1", """
                { "data": { "total": 1 }, "computers": [ { "client_id": "st-1", "name": "NB-1", "online": true } ] }
                """);
        var adapter = new SplashtopAdapter(new FakeHttpClientFactory(handler), NullLogger<SplashtopAdapter>.Instance);
        var config = new IntegrationConfig
        {
            Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop",
            Settings = new Dictionary<string, string> { ["teamId"] = "42", ["pageSize"] = "1" },
            Secrets = new Dictionary<string, string> { ["apiToken"] = "tok" },
        };

        var result = await adapter.FetchAsync(config, CancellationToken.None);

        var rec = Assert.Single(result.Records);
        Assert.Equal("st-1", rec.RecordId);
        Assert.Equal(2, handler.Requests.Count); // stopped immediately after page 2 added 0 new records
    }

    [Fact]
    public async Task Splashtop_rejects_path_template_pointing_to_other_host()
    {
        var adapter = new SplashtopAdapter(new FakeHttpClientFactory(new FakeHandler()), NullLogger<SplashtopAdapter>.Instance);
        var config = new IntegrationConfig
        {
            Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop",
            Settings = new Dictionary<string, string> { ["teamId"] = "42", ["pathTemplate"] = "https://evil.example/steal" },
            Secrets = new Dictionary<string, string> { ["apiToken"] = "tok" },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.FetchAsync(config, CancellationToken.None));
    }

    [Fact]
    public async Task Falcon_test_does_not_reuse_cached_token_when_client_secret_changes()
    {
        var cache = new FalconTokenCache();
        var handler = new FakeHandler()
            .On("POST", "/oauth2/token", req =>
            {
                var body = req.Content!.ReadAsStringAsync().Result;
                if (body.Contains("client_secret=good-secret"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"tok-good","expires_in":1800}""") };
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"errors":[{"message":"invalid"}]}""") };
            })
            .Json("GET", "/devices/queries/devices-scroll/v1?limit=1", """{"meta":{"pagination":{"total":0}},"resources":[]}""");
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), cache, NullLogger<CrowdStrikeAdapter>.Instance);

        IntegrationConfig Cfg(string secret) => new()
        {
            Id = "falcon", Type = IntegrationType.CrowdStrike, Name = "Falcon",
            Settings = new Dictionary<string, string> { ["baseUrl"] = "api.eu-1.crowdstrike.com", ["clientId"] = "cid" },
            Secrets = new Dictionary<string, string> { ["clientSecret"] = secret },
        };

        var ok = await adapter.TestAsync(Cfg("good-secret"), CancellationToken.None);
        Assert.True(ok.Ok);

        // Testing with a wrong secret must fail instead of returning a false positive from cache.
        var bad = await adapter.TestAsync(Cfg("wrong-secret"), CancellationToken.None);
        Assert.False(bad.Ok);
    }

    [Fact]
    public void FalconMapper_reads_architectures_array_when_singular_architecture_is_missing()
    {
        using var doc = JsonDocument.Parse("""
            {"name":"7-Zip","version":"24.08","vendor":"Igor Pavlov","architectures":["x64","arm64"],"host":{"aid":"aid-1"}}
            """);
        var mapped = FalconMapper.MapApplication(doc.RootElement);
        Assert.NotNull(mapped);
        Assert.Equal("aid-1", mapped!.Value.Aid);
        Assert.Equal("x64", mapped.Value.Item.Architecture);
    }
}
