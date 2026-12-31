using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Model;
using TopFeed.Sources.Proxies;

namespace TopFeed.Sources.Tests;

/// <summary>What an integration proxy and TopFeed send each other.</summary>
public sealed class ProxyProtocolTests
{
    private static SourceRecord Record(int n) => new()
    {
        Source = SourceKind.VCenter, RecordId = $"vm-{n}", Ids = new() { Hostname = $"host-{n}", Imeis = ["490154203237518"] }, LastSeen = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        Fields = new Dictionary<string, FieldValue> { ["hostname"] = new($"host-{n}") },
        Adapters = [new("00:11:22:33:44:55", IpAddresses: ["10.0.0.1"])],
        Drives = [new("Disk 1", SizeGb: 512, Volumes: [new("C:", 500, 100)])],
        Software = new([new("7-Zip", "24.08")], IsComplete: true),
        UnreadFields = [SourceRecord.UnreadDrives, "description"],
    };

    [Fact]
    public void Records_arrive_as_they_were_read()
    {
        var sent = Enumerable.Range(0, 300).Select(Record).ToList();
        var parts = ProxyRecords.Pack(sent, partSize: 20_000);
        Assert.InRange(parts.Count, 3, 300);
        var got = parts.SelectMany(p => ProxyRecords.Unpack(p, SourceKind.VCenter)).ToList();
        Assert.Equal(sent.Select(r => r.RecordId), got.Select(r => r.RecordId));
        var (a, b) = (sent[42], got[42]);
        Assert.Equal((a.Ids.Hostname, a.LastSeen, a.Field("hostname"), a.Adapters[0].Mac), (b.Ids.Hostname, b.LastSeen, b.Field("hostname"), b.Adapters[0].Mac));
        Assert.Equal(["10.0.0.1"], b.Adapters[0].IpAddresses!);
        Assert.Equal("C:", b.Drives!.Single().Volumes!.Single().Name);
        Assert.Equal((true, "7-Zip"), (b.Software!.IsComplete, b.Software.Items.Single().Name));
        // Not part of a record's own JSON, and without it a failed request would empty the value.
        Assert.Equal(a.UnreadFields, b.UnreadFields);
        Assert.Empty(ProxyRecords.Pack([]));
    }

    private static byte[] Part(string json)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) gzip.Write(Encoding.UTF8.GetBytes(json));
        return packed.ToArray();
    }

    [Fact]
    public void What_a_record_must_not_contain_is_left_out()
    {
        var r = ProxyRecords.Unpack(Part("""
            [{"record":{"source":"VCenter","recordId":"vm-1","integrationId":"intune","ids":{"hostname":"h","imeis":[null]},
              "fields":{"hostname":null,"model":{"value":"M"}},
              "adapters":[null,{"mac":" "},{"mac":"00:11:22:33:44:55","ipAddresses":[null,"10.0.0.1"]}],
              "drives":[null,{"name":"Disk 1","volumes":[null]}],
              "software":{"items":[null,{"name":""},{"name":"7-Zip"}],"isComplete":true},
              "access":{"accounts":[]}},
              "unread":[null,"model"]}]
            """), SourceKind.VCenter).Single();
        Assert.Equal("", r.IntegrationId);
        Assert.Empty(r.Ids.Imeis);
        Assert.Equal(["model"], r.Fields.Keys);
        Assert.Equal(["10.0.0.1"], r.Adapters.Single().IpAddresses!);
        Assert.Empty(r.Drives!.Single().Volumes!);
        Assert.Equal("7-Zip", r.Software!.Items.Single().Name);
        Assert.Null(r.Access);
        Assert.Equal(["model"], r.UnreadFields);
    }

    [Theory]
    [InlineData("""[null]""")]
    [InlineData("""[{"record":null}]""")]
    [InlineData("""[{"record":{"source":"Intune","recordId":"1"}}]""")] // the integration reads something else
    [InlineData("""[{"record":{"source":"VCenter","recordId":" "}}]""")]
    [InlineData("""[{"record":{"source":"VCenter","recordId":"1","ids":null}}]""")]
    [InlineData("""[{"record":{"source":"VCenter","recordId":"1","fields":null}}]""")]
    [InlineData("""[{"record":{"source":"VCenter"}}]""")]
    [InlineData("""{"a":1}""")]
    [InlineData("""not JSON""")]
    public void A_part_that_cannot_be_used_is_refused(string json) =>
        Assert.Throws<InvalidDataException>(() => ProxyRecords.Unpack(Part(json), SourceKind.VCenter));

    [Fact]
    public void A_part_that_unpacks_to_far_more_than_allowed_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => ProxyRecords.Unpack(Part("[" + new string(' ', ProxyRecords.MaxPartSize + 1) + "]"), SourceKind.VCenter));
        Assert.Throws<InvalidDataException>(() => ProxyRecords.Unpack("not gzip"u8.ToArray(), SourceKind.VCenter));
    }

    [Fact]
    public void Both_sides_work_out_the_same_short_code()
    {
        var secret = ProxyProtocol.NewSecret();
        Assert.True(ProxyProtocol.LooksLikeSecret(secret));
        Assert.False(ProxyProtocol.LooksLikeSecret(secret.ToUpperInvariant() + "0"));
        Assert.Matches("^[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}$", ProxyProtocol.Code(ProxyProtocol.Hash(secret)));
        Assert.Equal(ProxyProtocol.Code(ProxyProtocol.Hash(secret)), ProxyProtocol.Code(ProxyProtocol.Hash(secret)));
        Assert.NotEqual(ProxyProtocol.Code(ProxyProtocol.Hash(secret)), ProxyProtocol.Code(ProxyProtocol.Hash(ProxyProtocol.NewSecret())));
    }

    [Theory]
    [InlineData("POST", "/api/v1/agent/checkin", true)]
    [InlineData("GET", "/api/v1/agent/extensions/printers", true)]
    [InlineData("GET", "/agent/windows", true)]
    [InlineData("GET", "/api/v1/agent/checkin", false)]
    [InlineData("GET", "/api/v1/agent/extensions/a/b", false)]
    [InlineData("POST", "/api/v1/admin/run", false)]
    [InlineData("POST", "/api/v1/proxy/checkin", false)]
    [InlineData("GET", "/agent", false)]
    [InlineData("GET", "/", false)]
    public void Only_requests_of_push_agents_are_passed_on(string method, string path, bool passed) => Assert.Equal(passed, ProxyProtocol.IsAgentRequest(method, path));

    [Fact]
    public void Settings_that_leave_the_proxy_are_no_secrets()
    {
        var types = Enum.GetValues<IntegrationType>().Where(IntegrationRules.IsPulled).ToList();
        using var services = new ServiceCollection().AddLogging().AddTopFeedSources().BuildServiceProvider();
        var factory = services.GetRequiredService<ISourceAdapterFactory>();
        foreach (var t in types)
            Assert.DoesNotContain(factory.SettingsFor(t), s => s is { Shared: true, IsSecret: true });
        Assert.Contains(factory.SettingsFor(IntegrationType.Splashtop), s => s is { Key: "sessionLink", Shared: true });
        Assert.Contains(factory.SettingsFor(IntegrationType.Intune), s => s is { Key: "includeSoftware", Shared: true });
    }
}
