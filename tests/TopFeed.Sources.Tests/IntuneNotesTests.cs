using System.Net;
using System.Text;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.Intune;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

/// <summary>Notes of Intune devices as description: read per device in Graph batches, only when switched on.</summary>
public sealed class IntuneNotesTests
{
    static IntuneNotesTests() => HttpSend.Delay = (_, _) => Task.CompletedTask;

    private sealed class Credential : TokenCredential, IGraphCredentialFactory
    {
        public override AccessToken GetToken(TokenRequestContext c, CancellationToken ct) => new("tok", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext c, CancellationToken ct) => new(GetToken(c, ct));
        public TokenCredential Create(IntegrationConfig config) => this;
    }

    private static IntegrationConfig Config(string? notes) => new()
    {
        Id = "intune", Type = IntegrationType.Intune, Name = "Intune",
        Settings = notes is null ? [] : new Dictionary<string, string> { ["includeNotes"] = notes },
    };

    private static string Devices(int count, int personal = 0) => JsonSerializer.Serialize(new
    {
        value = Enumerable.Range(1, count).Select(i => new { id = $"dev-{i}", deviceName = $"NB-{i}", managedDeviceOwnerType = i <= personal ? "personal" : "company" }),
    });

    /// <summary>Answers a batch with what <paramref name="answer"/> says per device, in reverse order as Graph may.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Batch(List<List<string>> batches, Func<string, object> answer) => req =>
    {
        using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        var asked = doc.RootElement.GetProperty("requests").EnumerateArray().Select(r => (
            Id: r.GetProperty("id").GetString()!, Method: r.GetProperty("method").GetString(), Url: r.GetProperty("url").GetString()!)).ToList();
        Assert.All(asked, a => { Assert.Equal("GET", a.Method); Assert.EndsWith("?$select=id,notes", a.Url); });
        var devices = asked.Select(a => (a.Id, Device: a.Url.Split('?')[0].Split('/')[^1])).ToList();
        lock (batches) batches.Add(devices.Select(d => d.Device).ToList());
        var responses = devices.AsEnumerable().Reverse().Select(d =>
        {
            var node = JsonSerializer.SerializeToNode(answer(d.Device))!;
            node["id"] = d.Id;
            return node;
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { responses }), Encoding.UTF8, "application/json") };
    };

    private static Task<SourceFetchResult> FetchAsync(FakeHandler handler, string? notes = "true") =>
        new IntuneAdapter(new FakeHttpClientFactory(handler), new Credential(), NullLogger<IntuneAdapter>.Instance).FetchAsync(Config(notes), CancellationToken.None);

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Off_by_default_no_batch_is_sent(string? setting)
    {
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", Devices(2));
        var result = await FetchAsync(handler, setting);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.All(result.Records, r => { Assert.Null(r.Field(FieldKeys.Description)); Assert.Empty(r.UnreadFields); });
    }

    [Fact]
    public async Task Notes_are_read_in_batches_of_20_and_belong_to_the_right_device()
    {
        var batches = new List<List<string>>();
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", Devices(46, personal: 1))
            .On("POST", "/v1.0/$batch", Batch(batches, d => new { status = 200, body = new { id = d, notes = d == "dev-3" ? null : $"Note of {d}\r\nline 2" } }));

        var result = await FetchAsync(handler);

        Assert.Empty(result.Warnings);
        Assert.Equal([5, 20, 20], batches.Select(b => b.Count).Order());
        Assert.DoesNotContain("dev-1", batches.SelectMany(b => b)); // personal
        foreach (var r in result.Records)
            Assert.Equal(r.RecordId is "dev-1" or "dev-3" ? null : $"Note of {r.RecordId} line 2", r.Field(FieldKeys.Description));
        Assert.All(result.Records, r => Assert.Empty(r.UnreadFields));
    }

    [Fact]
    public async Task Throttled_devices_are_asked_again()
    {
        var batches = new List<List<string>>();
        var first = true;
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", Devices(3))
            .On("POST", "/v1.0/$batch", Batch(batches, d =>
            {
                if (d != "dev-2" || !first) return new { status = 200, body = new { notes = "Note " + d } };
                first = false;
                return new { status = 429, headers = new Dictionary<string, string> { ["Retry-After"] = "7" } };
            }));

        var result = await FetchAsync(handler);

        Assert.Equal(2, batches.Count);
        Assert.Equal(["dev-2"], batches[1]);
        Assert.All(result.Records, r => Assert.Equal("Note " + r.RecordId, r.Field(FieldKeys.Description)));
    }

    [Fact]
    public async Task One_failed_device_does_not_stop_the_others_and_is_marked_unread()
    {
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", Devices(60))
            .On("POST", "/v1.0/$batch", Batch([], d => d == "dev-1" ? new { status = 500 } : new { status = 200, body = new { notes = "x" } }));

        var result = await FetchAsync(handler);

        Assert.True(result.IsComplete);
        Assert.Contains("Notes of 1 devices", Assert.Single(result.Warnings));
        Assert.Equal([FieldKeys.Description], result.Records.Single(r => r.RecordId == "dev-1").UnreadFields);
        Assert.Equal(59, result.Records.Count(r => r.Field(FieldKeys.Description) == "x"));
    }

    [Fact]
    public async Task A_refused_batch_keeps_the_devices_and_marks_all_notes_unread()
    {
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", Devices(100))
            .Status("POST", "/v1.0/$batch", HttpStatusCode.Forbidden);

        var result = await FetchAsync(handler);

        Assert.True(result.IsComplete);
        Assert.Equal(100, result.Records.Count);
        Assert.Contains("HTTP 403", Assert.Single(result.Warnings));
        Assert.All(result.Records, r => Assert.Equal([FieldKeys.Description], r.UnreadFields));
        Assert.True(handler.Requests.Count(r => r.Method == HttpMethod.Post) <= 2); // not one per batch
    }
}
