using System.Net;
using System.Text;
using System.Text.Json;
using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.AzureVms;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.Intune;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

/// <summary>Azure virtual machines through Resource Graph. The responses follow Microsoft's documentation, not a real tenant.</summary>
public sealed class AzureAdapterTests
{
    static AzureAdapterTests() => HttpSend.Delay = (_, _) => Task.CompletedTask;

    private const string SubA = "aaaaaaaa-0000-0000-0000-000000000001", SubB = "bbbbbbbb-0000-0000-0000-000000000002";
    private const string QueryPath = "/providers/Microsoft.ResourceGraph/resources";

    private sealed class Credential : TokenCredential, IGraphCredentialFactory
    {
        public List<string> Scopes { get; } = [];
        public override AccessToken GetToken(TokenRequestContext c, CancellationToken ct) { Scopes.AddRange(c.Scopes); return new("tok", DateTimeOffset.UtcNow.AddHours(1)); }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext c, CancellationToken ct) => new(GetToken(c, ct));
        public TokenCredential Create(IntegrationConfig config) => this;
    }

    private static string VmId(int n) => $"4c4c4544-0000-4000-8000-{n:D12}";
    private static string ResourceId(string name, string sub = SubA) => $"/subscriptions/{sub}/resourceGroups/RG-Servers/providers/Microsoft.Compute/virtualMachines/{name}";

    private static Dictionary<string, object?> Vm(int n, string name, Action<Dictionary<string, object?>>? change = null)
    {
        var vm = new Dictionary<string, object?>
        {
            ["id"] = ResourceId(name), ["name"] = name, ["location"] = "switzerlandnorth", ["resourceGroup"] = "rg-servers", ["subscriptionId"] = SubA,
            ["tags"] = new Dictionary<string, string> { ["Cost Center"] = "4100", ["hidden-link:x"] = "y" },
            ["vmId"] = VmId(n), ["vmSize"] = "Standard_D2s_v5", ["osType"] = "Windows", ["imagePublisher"] = "MicrosoftWindowsServer", ["imageOffer"] = "WindowsServer",
            ["configuredName"] = name, ["computerName"] = name.ToUpperInvariant(), ["osName"] = "Windows Server 2022 Datacenter", ["osVersion"] = "10.0.20348.2966",
            ["powerState"] = "PowerState/running", ["scaleSet"] = "",
        };
        change?.Invoke(vm);
        return vm;
    }

    private static void Off(Dictionary<string, object?> vm)
    {
        vm["powerState"] = "PowerState/deallocated";
        vm["computerName"] = vm["osName"] = vm["osVersion"] = "";
    }

    private static HttpResponseMessage Ok(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static Dictionary<string, object?> Page(object[] rows, string? next = null, bool truncated = false)
    {
        var page = new Dictionary<string, object?> { ["totalRecords"] = rows.Length, ["count"] = rows.Length, ["data"] = rows, ["resultTruncated"] = truncated ? "true" : "false" };
        if (next is not null) page["$skipToken"] = next;
        return page;
    }

    private static FakeHandler Azure(object[] vms, object[]? nics = null, (string, string)[]? subscriptions = null, object[]? disks = null) => new FakeHandler()
        .On("GET", "/subscriptions", _ => Ok(new { value = (subscriptions ?? [(SubA, "Production")]).Select(s => new { subscriptionId = s.Item1, displayName = s.Item2, state = "Enabled" }) }))
        .On("POST", QueryPath, req => Ok(Page(Asks(req, "networkinterfaces") ? nics ?? [] : Asks(req, "compute/disks") ? disks ?? [] : vms)));

    private static bool Asks(HttpRequestMessage req, string type) => Body(req).GetProperty("query").GetString()!.Contains(type);

    private static JsonElement Body(HttpRequestMessage req) => JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone();

    private static AzureAdapter Adapter(FakeHandler handler, Credential? credential = null) =>
        new(new FakeHttpClientFactory(handler), credential ?? new Credential(), NullLogger<AzureAdapter>.Instance);

    private static IntegrationConfig Config(params (string Key, string Value)[] settings) => new()
    {
        Id = "azure", Type = IntegrationType.Azure, Name = "Azure", Settings = settings.ToDictionary(s => s.Key, s => s.Value),
    };

    private static Task<SourceFetchResult> FetchAsync(FakeHandler handler, params (string, string)[] settings) =>
        Adapter(handler).FetchAsync(Config(settings), CancellationToken.None);

    private static async Task<SourceRecord> OneAsync(Action<Dictionary<string, object?>>? change = null, object[]? nics = null) =>
        Assert.Single((await FetchAsync(Azure([Vm(1, "srv-web01", change)], nics))).Records);

    [Fact]
    public async Task Running_vm_is_mapped_with_its_interfaces()
    {
        object Nic(string name, string mac, bool primary, params object[] ips) =>
            new { id = "/nic/" + name, vm = ResourceId("srv-web01").ToUpperInvariant(), mac, primary, ipConfigurations = ips };
        object Ip(string ip, bool primary) => new { properties = new { privateIPAddress = ip, primary } };
        var credential = new Credential();
        var handler = Azure([Vm(1, "srv-web01")],
        [
            Nic("b", "00-0D-3A-00-00-02", false, Ip("10.0.1.9", true)),
            Nic("a", "00-0D-3A-00-00-01", true, Ip("10.0.0.16/28", false), Ip("10.0.0.5", false), Ip("10.0.0.4", true)),
        ]);

        var result = await Adapter(handler, credential).FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Empty(result.Warnings);
        Assert.Equal(["https://management.azure.com/.default"], credential.Scopes.Distinct());
        Assert.All(handler.Requests, r => Assert.Equal("management.azure.com", r.RequestUri!.Host));
        var r = Assert.Single(result.Records);
        Assert.Equal((SourceKind.Azure, VmId(1), VmId(1)), (r.Source, r.RecordId, r.Ids.SmbiosUuid));
        Assert.Null(r.Ids.Serial);
        Assert.NotNull(r.LastSeen);
        Assert.Empty(r.UnreadFields);
        var expected = new Dictionary<string, string>
        {
            [FieldKeys.Hostname] = "SRV-WEB01", [FieldKeys.OsName] = "Windows Server 2022 Datacenter", [FieldKeys.OsVersion] = "10.0.20348.2966",
            [FieldKeys.OsFamily] = "Windows", [FieldKeys.Manufacturer] = "Microsoft Corporation", [FieldKeys.Model] = "Virtual Machine",
            [FieldKeys.IsVirtual] = "true", [FieldKeys.ServerType] = "virtual", [FieldKeys.PowerState] = "powered_on", [FieldKeys.IpAddress] = "10.0.0.4",
            [FieldKeys.VmName] = "srv-web01", [FieldKeys.AzureVmSize] = "Standard_D2s_v5", [FieldKeys.AzureRegion] = "switzerlandnorth",
            [FieldKeys.AzureResourceGroup] = "RG-Servers", [FieldKeys.AzureSubscription] = "Production", [FieldKeys.AzureResourceId] = ResourceId("srv-web01"),
            ["custom_azure_tag_cost_center"] = "4100",
        };
        Assert.Equal(expected.OrderBy(x => x.Key), r.Fields.ToDictionary(f => f.Key, f => f.Value.Value!).OrderBy(x => x.Key));
        Assert.Equal(["00-0D-3A-00-00-01", "00-0D-3A-00-00-02"], r.Adapters.Select(a => a.Mac));
        Assert.All(r.Adapters, a => Assert.True(MacAddressNormalizer.CanSeedIndex(a, r.Source) && MacAddressNormalizer.CheckRecordSide(a, r.Source) == MacRejectReason.None));
        Assert.Equal((DeviceType.Server, ServerType.Virtual), (DeviceClassifier.Classify(r).Type, DeviceClassifier.Classify(r).ServerType));
        var row = SourcesGridBuilder.Row(r, "Azure", null, false, DateTimeOffset.UtcNow);
        Assert.Equal("https://portal.azure.com/#resource" + ResourceId("srv-web01"), row.Url);
        Assert.Equal("VM: srv-web01, Subscription: Production, Resource group: RG-Servers, Region: switzerlandnorth", row.Details);
    }

    [Fact]
    public async Task Disks_are_the_drives_of_their_vm_and_stay_when_they_cannot_be_read()
    {
        object Disk(string name, int gb, string sku, string os, string vm) => new { id = "/disk/" + name, vm = ResourceId(vm).ToUpperInvariant(), name, sizeGb = gb, sku, osType = os };
        object[] disks = [Disk("a-data", 1024, "StandardSSD_LRS", "", "srv-web01"), Disk("b-os", 127, "Premium_ZRS", "Windows", "srv-web01"), Disk("c", 30, "Standard_LRS", "Linux", "other")];
        var r = Assert.Single((await FetchAsync(Azure([Vm(1, "srv-web01")], disks: disks))).Records);
        Assert.Equal([new Drive("b-os", "Premium SSD", "Virtual", 127), new Drive("a-data", "Standard SSD", "Virtual", 1024)], r.Drives!);

        var refused = Azure([Vm(1, "srv-web01")]);
        refused.On("POST", QueryPath, req => Asks(req, "compute/disks") ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") }
            : Ok(Page(Asks(req, "networkinterfaces") ? [] : [Vm(1, "srv-web01")])));
        var result = await FetchAsync(refused);
        Assert.True(result.IsComplete);
        Assert.Contains("The disks could not be read", Assert.Single(result.Warnings));
        Assert.Contains(SourceRecord.UnreadDrives, Assert.Single(result.Records).UnreadFields);
    }

    [Fact]
    public async Task Vm_that_is_off_has_no_date_and_says_what_it_could_not_report()
    {
        var r = await OneAsync(Off);
        Assert.Null(r.LastSeen);
        Assert.Equal("powered_off", r.Field(FieldKeys.PowerState));
        Assert.Equal(("srv-web01", "Windows Server"), (r.Field(FieldKeys.Hostname), r.Field(FieldKeys.OsName)));
        Assert.Equal(new[] { FieldKeys.Hostname, FieldKeys.OsName, FieldKeys.OsVersion, FieldKeys.ServerType }.Order(), r.UnreadFields.Order());
    }

    [Theory]
    [InlineData("PowerState/stopped", "powered_off")]
    [InlineData("PowerState/starting", "starting")]
    [InlineData("", null)]
    public async Task Power_states(string code, string? expected) =>
        Assert.Equal(expected, (await OneAsync(v => v["powerState"] = code)).Field(FieldKeys.PowerState));

    [Theory]
    [InlineData("Linux", "ubuntu", "", "Ubuntu Linux", DeviceType.Server)]
    [InlineData("Linux", "flatcar", "", "flatcar Linux", DeviceType.Server)]
    [InlineData("Linux", "", "", "Linux", DeviceType.Server)]
    [InlineData("Windows", "Windows 11 Enterprise multi-session", "", "Windows 11 Enterprise multi-session", DeviceType.Computer)]
    [InlineData("Windows", "", "MicrosoftWindowsDesktop", "Windows", DeviceType.Computer)]
    public async Task Operating_system_decides_the_type(string osType, string reported, string publisher, string expected, DeviceType type)
    {
        var r = await OneAsync(v => { v["osType"] = osType; v["osName"] = reported; v["imagePublisher"] = publisher; v["imageOffer"] = ""; });
        Assert.Equal(expected, r.Field(FieldKeys.OsName));
        Assert.Equal(type, DeviceClassifier.Classify(r).Type);
        Assert.Equal(type == DeviceType.Server ? "virtual" : null, r.Field(FieldKeys.ServerType));
    }

    [Fact]
    public async Task All_pages_are_read_with_the_skip_token()
    {
        var handler = Azure([]).On("POST", QueryPath, req =>
        {
            var body = Body(req);
            if (body.GetProperty("query").GetString() is { } q && (q.Contains("networkinterfaces") || q.Contains("compute/disks"))) return Ok(Page([]));
            Assert.Contains("order by id asc", body.GetProperty("query").GetString());
            var options = body.GetProperty("options");
            Assert.Equal(("objectArray", 1000), (options.GetProperty("resultFormat").GetString(), options.GetProperty("$top").GetInt32()));
            Assert.Equal([SubA], body.GetProperty("subscriptions").EnumerateArray().Select(s => s.GetString()));
            return Ok(options.TryGetProperty("$skipToken", out var t)
                ? Page([Vm(t.GetString() == "p2" ? 2 : 3, "vm-" + t.GetString())], t.GetString() == "p2" ? "p3" : null)
                : Page([Vm(1, "vm-p1")], "p2", truncated: true));
        });
        var result = await FetchAsync(handler);
        Assert.True(result.IsComplete);
        Assert.Equal([VmId(1), VmId(2), VmId(3)], result.Records.Select(r => r.RecordId));
    }

    [Fact]
    public async Task Cut_off_result_is_incomplete_and_a_failed_page_fails_the_run()
    {
        var cut = await FetchAsync(Azure([]).On("POST", QueryPath, _ => Ok(Page([], truncated: true))));
        Assert.False(cut.IsComplete);
        Assert.NotEmpty(cut.Warnings);

        var failing = Azure([]).On("POST", QueryPath, req => Body(req).GetProperty("options").TryGetProperty("$skipToken", out _)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") } : Ok(Page([Vm(1, "a")], "next")));
        var ex = await Assert.ThrowsAsync<SourceApiException>(() => FetchAsync(failing));
        Assert.Contains("Azure", ex.Message);
        Assert.DoesNotContain("Graph POST", ex.Message);

        await Assert.ThrowsAsync<SourceApiException>(() => FetchAsync(Azure([]).On("POST", QueryPath, _ => Ok(Page([], "same")))));
    }

    [Fact]
    public async Task Listed_subscriptions_limit_the_query_and_a_missing_one_makes_the_list_incomplete()
    {
        (string, string)[] both = [(SubA, "Production"), (SubB, "Test")];
        var handler = Azure([Vm(1, "a")], subscriptions: both);
        Assert.True((await FetchAsync(handler, ("subscriptions", "production"))).IsComplete);
        Assert.All(handler.Bodies.Where(b => b.Length > 0), b => Assert.DoesNotContain(SubB, b));

        var missing = await FetchAsync(Azure([Vm(1, "a")], subscriptions: both), ("subscriptions", $"{SubA.ToUpperInvariant()}, Gone"));
        Assert.False(missing.IsComplete);
        Assert.Contains("Gone", Assert.Single(missing.Warnings));
    }

    [Fact]
    public async Task No_readable_subscription_is_an_error_and_never_an_empty_list()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => FetchAsync(Azure([], subscriptions: [])));
        Assert.Contains("Reader", ex.Message);
        var test = await Adapter(Azure([], subscriptions: [])).TestAsync(Config(), CancellationToken.None);
        Assert.False(test.Ok);
        Assert.Contains("Reader", test.Message);
    }

    [Fact]
    public async Task A_next_link_to_another_host_is_not_followed()
    {
        var handler = Azure([]).On("GET", "/subscriptions", _ => Ok(new { value = Array.Empty<object>(), nextLink = "https://evil.example/subscriptions" }));
        await Assert.ThrowsAsync<SourceApiException>(() => FetchAsync(handler));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Scale_sets_and_excluded_tags_are_left_out()
    {
        object[] vms =
        [
            Vm(1, "plain"), Vm(2, "scaled", v => v["scaleSet"] = "/subscriptions/x/virtualMachineScaleSets/web"),
            Vm(3, "spark", v => v["tags"] = new Dictionary<string, string> { ["vendor"] = "Databricks" }), Vm(4, "untagged", v => v["tags"] = null),
        ];
        async Task<string> Names(params (string, string)[] s) => string.Join(",", (await FetchAsync(Azure(vms), s)).Records.Select(r => r.Field(FieldKeys.VmName)));
        Assert.Equal("plain,spark,untagged", await Names());
        Assert.Equal("plain,scaled,spark,untagged", await Names(("includeScaleSets", "true")));
        Assert.Equal("plain,untagged", await Names(("excludeTag", "Vendor = databricks")));
        Assert.Equal("plain,untagged", await Names(("excludeTag", "Vendor")));
        Assert.Equal("plain,spark,untagged", await Names(("excludeTag", "Vendor=other")));
    }

    [Fact]
    public async Task Connection_test_counts_the_virtual_machines()
    {
        var handler = Azure([]).On("POST", QueryPath, _ => Ok(Page([new { vms = 12 }])));
        var ok = await Adapter(handler).TestAsync(Config(), CancellationToken.None);
        Assert.Equal((true, "Connected to Azure: 1 subscription readable, 12 virtual machines."), (ok.Ok, ok.Message));
        Assert.False((await Adapter(handler).TestAsync(Config(("subscriptions", "Production,Gone")), CancellationToken.None)).Ok);
    }
}
