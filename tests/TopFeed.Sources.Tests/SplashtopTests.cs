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
}
