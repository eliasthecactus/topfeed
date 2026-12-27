using System.IO.Compression;
using System.Net;
using System.Text;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.Intune;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

public class IntuneAdapterTests
{
    static IntuneAdapterTests() => HttpSend.Delay = (_, _) => Task.CompletedTask;

    private sealed class StaticCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("tok", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }

    private sealed class StaticCredentialFactory : IGraphCredentialFactory
    {
        public TokenCredential Create(IntegrationConfig config) => new StaticCredential();
    }

    private static IntegrationConfig Config(bool software = false) => new()
    {
        Id = "intune", Type = IntegrationType.Intune, Name = "Intune",
        Settings = new Dictionary<string, string> { ["tenantId"] = "t", ["clientId"] = "c", ["includeSoftware"] = software ? "true" : "false" },
    };

    private const string Page1 = """
        {
          "@odata.nextLink": "https://graph.microsoft.com/v1.0/deviceManagement/managedDevices?$skiptoken=abc",
          "value": [{
            "id": "11111111-aaaa-bbbb-cccc-000000000001", "deviceName": "NB-1001", "serialNumber": "5CG1234567", "imei": "", "meid": null,
            "manufacturer": "HP", "model": "HP EliteBook 840 G10", "operatingSystem": "Windows", "osVersion": "10.0.26100.2605",
            "lastSyncDateTime": "2026-12-09T08:15:00Z", "managedDeviceOwnerType": "company", "azureADDeviceId": "22222222-aaaa-bbbb-cccc-000000000001",
            "wiFiMacAddress": "D8F883112233", "userPrincipalName": "user001@example.ch", "complianceState": "compliant", "isEncrypted": true,
            "joinType": "hybridAzureADJoined", "deviceType": "windowsRT", "managementState": "managed"
          }]
        }
        """;

    private const string Page2 = """
        {
          "value": [{
            "id": "11111111-aaaa-bbbb-cccc-000000000002", "deviceName": "user004_iPhone", "serialNumber": "", "imei": "35 123456 789012 3",
            "manufacturer": "Apple", "model": "iPhone 15", "operatingSystem": "iOS", "osVersion": "18.2",
            "lastSyncDateTime": "0001-01-01T00:00:00Z", "managedDeviceOwnerType": "personal", "azureADDeviceId": "00000000-0000-0000-0000-000000000000",
            "wiFiMacAddress": "", "complianceState": "noncompliant", "isEncrypted": false, "managementState": "retirePending"
          }]
        }
        """;

    [Theory]
    [InlineData("secured", "secured")]
    [InlineData("lowSeverity", "low")]
    [InlineData("mediumSeverity", "medium")]
    [InlineData("highSeverity", "high")]
    [InlineData("compromised", "compromised")]
    [InlineData("unknown", null)]
    [InlineData("activated", null)] // about the connection to the partner, not about the risk
    [InlineData("misconfigured", null)]
    public void Risk_level_comes_from_the_connected_security_partner(string state, string? expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse($$"""{ "id": "d", "partnerReportedThreatState": "{{state}}" }""");
        Assert.Equal(expected, IntuneMapper.Map("intune", doc.RootElement)!.Field(FieldKeys.RiskLevel));
    }

    [Fact]
    public async Task Fetch_follows_nextLink_and_maps_devices()
    {
        var handler = new FakeHandler()
            .Json("GET", "/v1.0/deviceManagement/managedDevices?$select=", Page1)
            .Json("GET", "/v1.0/deviceManagement/managedDevices?$skiptoken=abc", Page2);
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new StaticCredentialFactory(), NullLogger<IntuneAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(2, result.Records.Count);
        Assert.Equal("Bearer tok", handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Contains("$select=id,deviceName", Uri.UnescapeDataString(handler.Requests[0].RequestUri!.ToString()));

        var nb = result.Records[0];
        Assert.Equal(SourceKind.Intune, nb.Source);
        Assert.Equal("11111111-aaaa-bbbb-cccc-000000000001", nb.RecordId);
        Assert.Equal(nb.RecordId, nb.Ids.IntuneDeviceId);
        Assert.Equal("5CG1234567", nb.Ids.Serial);
        Assert.Equal("22222222-aaaa-bbbb-cccc-000000000001", nb.Ids.EntraDeviceId);
        Assert.Equal(Ownership.Corporate, nb.Ownership);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 8, 15, 0, TimeSpan.Zero), nb.LastSeen);
        Assert.Equal("user001@example.ch", nb.Field(FieldKeys.PrimaryUser));
        Assert.Equal("true", nb.Field(FieldKeys.IsEncrypted));
        Assert.Equal("hybridAzureADJoined", nb.Field("join_type"));
        Assert.Equal("windowsRT", nb.Field(FieldKeys.DeviceType));
        var wifi = Assert.Single(nb.Adapters);
        Assert.Equal(AdapterType.Wifi, wifi.Type);
        Assert.Null(nb.Disabled);

        var phone = result.Records[1];
        Assert.Equal(Ownership.Personal, phone.Ownership);
        Assert.Null(phone.Ids.Serial);
        Assert.Equal(["351234567890123"], phone.Ids.Imeis);
        Assert.Null(phone.LastSeen); // 0001-01-01 = never
        Assert.Empty(phone.Adapters);
        Assert.NotNull(phone.Disabled);
        Assert.Contains("retirePending", phone.Disabled!.Reason);
    }

    [Fact]
    public async Task Retries_on_429_with_retry_after()
    {
        var calls = 0;
        var handler = new FakeHandler().On("GET", "/v1.0/deviceManagement/managedDevices", _ =>
        {
            if (calls++ == 0)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Page2, Encoding.UTF8, "application/json") };
        });
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new StaticCredentialFactory(), NullLogger<IntuneAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Single(result.Records);
    }

    [Fact]
    public async Task On_400_keeps_the_optional_properties_graph_accepts()
    {
        const string core = "/v1.0/deviceManagement/managedDevices?$select=id,deviceName,serialNumber,imei,meid,manufacturer,model,operatingSystem,osVersion,lastSyncDateTime,managedDeviceOwnerType,azureADDeviceId,wiFiMacAddress,userPrincipalName,complianceState,isEncrypted";
        var handler = new FakeHandler()
            .Status("GET", core + ",joinType", HttpStatusCode.BadRequest)
            .Status("GET", "/v1.0/deviceManagement/managedDevices?$select=id,joinType&$top=1", HttpStatusCode.BadRequest)
            .Status("GET", "/v1.0/deviceManagement/managedDevices?$select=id,deviceType&$top=1", HttpStatusCode.BadRequest)
            .Json("GET", "/v1.0/deviceManagement/managedDevices?$select=id,managementState&$top=1", """{"value":[]}""")
            .Status("GET", "/v1.0/deviceManagement/managedDevices?$select=id,chassisType&$top=1", HttpStatusCode.BadRequest)
            .Status("GET", "/v1.0/deviceManagement/managedDevices?$select=id,partnerReportedThreatState&$top=1", HttpStatusCode.BadRequest)
            .Json("GET", core + ",managementState", Page2);
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new StaticCredentialFactory(), NullLogger<IntuneAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        // managementState is kept, so the retire signal of the device still arrives.
        var record = Assert.Single(result.Records);
        Assert.NotNull(record.Disabled);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("joinType, deviceType, chassisType, partnerReportedThreatState", warning);
        Assert.DoesNotContain("managementState", warning);
    }

    [Fact]
    public async Task Software_report_is_exported_polled_and_attached()
    {
        var zip = Zip("AppInvRawData.csv", """
            ApplicationKey,ApplicationName,ApplicationPublisher,ApplicationShortVersion,ApplicationVersion,DeviceId,DeviceName,OSDescription,OSVersion,Platform,UserId,EmailAddress,UserName
            k1,"7-Zip 24.08 (x64)",Igor Pavlov,24.08,24.08,11111111-aaaa-bbbb-cccc-000000000001,NB-1001,Windows,10.0,Windows,u,e,n
            k2,"Contoso ""Pro"", Edition",Contoso,1.0,1.0.0.1,11111111-aaaa-bbbb-cccc-000000000001,NB-1001,Windows,10.0,Windows,u,e,n
            """);
        var polls = 0;
        var handler = new FakeHandler()
            .Json("GET", "/v1.0/deviceManagement/managedDevices", Page1.Replace("\"@odata.nextLink\": \"https://graph.microsoft.com/v1.0/deviceManagement/managedDevices?$skiptoken=abc\",", ""))
            .Json("POST", "/v1.0/deviceManagement/reports/exportJobs", """{ "id": "job-1", "status": "notStarted" }""")
            .On("GET", "/v1.0/deviceManagement/reports/exportJobs('job-1')", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(polls++ == 0
                    ? """{ "id": "job-1", "status": "inProgress" }"""
                    : """{ "id": "job-1", "status": "completed", "url": "https://blob.example.net/report.zip?sig=x" }"""),
            })
            .On("GET", "/report.zip", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new StaticCredentialFactory(), NullLogger<IntuneAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(software: true), CancellationToken.None);

        var sw = Assert.Single(result.Records).Software;
        Assert.NotNull(sw);
        Assert.True(sw!.IsComplete);
        Assert.Equal(2, sw.Items.Count);
        Assert.Contains(sw.Items, i => i.Name == "Contoso \"Pro\", Edition" && i.Version == "1.0.0.1" && i.Publisher == "Contoso");
        Assert.Contains("\"reportName\":\"AppInvRawData\"", handler.Bodies[handler.Requests.FindIndex(r => r.Method == HttpMethod.Post)]);
        // The SAS download must not carry the Graph token.
        Assert.Null(handler.Requests.Single(r => r.RequestUri!.Host == "blob.example.net").Headers.Authorization);
    }

    private static byte[] Zip(string name, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(archive.CreateEntry(name).Open());
            w.Write(content);
        }
        return ms.ToArray();
    }
}
