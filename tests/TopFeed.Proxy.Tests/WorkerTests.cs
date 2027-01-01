using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Dns;

namespace TopFeed.Proxy.Tests;

public sealed class WorkerTests
{
    private readonly FakeTopFeed _topfeed = new();

    private async Task<ProxyHost> StartAsync()
    {
        var proxy = new ProxyHost(_topfeed);
        await proxy.ConnectAsync();
        await proxy.AddAsync();
        return proxy;
    }

    [Fact]
    public async Task A_proxy_that_TopFeed_does_not_know_registers_and_reads_nothing_until_it_is_approved()
    {
        await using var proxy = await StartAsync();
        _topfeed.Status = ProxyStatus.Unknown;
        await proxy.ContactAsync();
        Assert.Equal(["/api/v1/proxy/checkin", "/api/v1/proxy/enroll"], _topfeed.Requests.Select(r => r.Path));
        Assert.All(_topfeed.Requests, r => Assert.Equal((proxy.Connection.Secret, "1"), (r.Headers[ProxyProtocol.SecretHeader], r.Headers[ProxyProtocol.VersionHeader])));
        Assert.Equal(ProxyStatus.Pending, proxy.Worker.Contact.Status);
        _topfeed.Status = ProxyStatus.Pending;
        await proxy.ContactAsync();
        Assert.Equal((0, false), (proxy.Sources.Reads, proxy.Worker.Contact.Works));

        _topfeed.Status = ProxyStatus.Approved;
        await proxy.ContactAsync();
        Assert.Equal((1, true, "OT"), (proxy.Sources.Reads, proxy.Worker.Contact.Works, proxy.Worker.Contact.NameInTopFeed));
        var s = _topfeed.LastSnapshot;
        Assert.Equal(("vcenter", 2, 1, true), (s.Integration, s.Records, s.Parts, s.IsComplete));
        Assert.Equal(["vm-1", "vm-2"], ProxyRecords.Unpack(_topfeed.Requests.Single(r => r.Method == "PUT").Body, SourceKind.VCenter).Select(r => r.RecordId));
        Assert.NotNull(proxy.Worker.StateOf("vcenter").DeliveredAt);

        // Not due again for an hour.
        await proxy.ContactAsync();
        Assert.Equal(1, proxy.Sources.Reads);
        Assert.Equal(s.Id, _topfeed.LastCheckIn.Integrations[0].Last!.Id);
    }

    [Fact]
    public async Task A_check_in_names_what_TopFeed_needs_and_no_credentials()
    {
        await using var proxy = new ProxyHost(_topfeed);
        await proxy.ConnectAsync();
        var settings = proxy.Services.GetRequiredService<ISourceAdapterFactory>().SettingsFor(IntegrationType.VCenter);
        await proxy.Integrations.SaveAsync(new() { Id = "vc", Type = IntegrationType.VCenter, Name = "vCenter", Enabled = true, IntervalMinutes = 30, Settings = settings.Where(s => !s.IsSecret).ToDictionary(s => s.Key, _ => "https://value.example.ch") },
            true, settings.Where(s => s.IsSecret).ToDictionary(s => s.Key, _ => "Very-Secret-1"), "admin");
        await proxy.ContactAsync();
        var said = _topfeed.LastCheckIn;
        var i = Assert.Single(said.Integrations);
        Assert.Equal(("OT network", "vc", "VCenter", true, 30), (said.Name, i.Key, i.Type, i.Enabled, i.IntervalMinutes));
        Assert.Equal(settings.Where(s => s.Shared).Select(s => s.Key).Order(), i.Settings.Keys.Order());
        Assert.All(_topfeed.Requests, r => Assert.DoesNotContain("Very-Secret-1", System.Text.Encoding.UTF8.GetString(r.Body)));
        Assert.InRange((DateTimeOffset.UtcNow - said.SentAt).TotalSeconds, -1, 30);
    }

    [Fact]
    public async Task Nothing_is_read_while_it_is_paused_refused_or_off()
    {
        await using var proxy = await StartAsync();
        _topfeed.Order = i => new(i.Key, true, "1", null);
        await proxy.ContactAsync();
        Assert.True(proxy.Worker.StateOf("vcenter").Paused);
        _topfeed.Order = i => new(i.Key, false, null, "Not this one.");
        await proxy.ContactAsync();
        Assert.Equal("Not this one.", proxy.Worker.StateOf("vcenter").Refused);
        _topfeed.Order = i => new(i.Key, false, "2", null);
        await proxy.Integrations.SetEnabledAsync("vcenter", false, "admin");
        await proxy.ContactAsync();
        Assert.False(_topfeed.LastCheckIn.Integrations[0].Enabled);
        Assert.Equal((0, 0), (proxy.Sources.Reads, _topfeed.Count(ProxyProtocol.Snapshots)));

        await proxy.Integrations.SetEnabledAsync("vcenter", true, "admin");
        await proxy.ContactAsync();
        Assert.Equal(1, proxy.Sources.Reads);
        Assert.Equal((false, (string?)null), (proxy.Worker.StateOf("vcenter").Paused, proxy.Worker.StateOf("vcenter").Refused));
    }

    [Fact]
    public async Task Read_now_in_TopFeed_or_here_reads_once()
    {
        await using var proxy = await StartAsync();
        await proxy.ContactAsync();
        _topfeed.Order = i => new(i.Key, false, "17", null);
        await proxy.ContactAsync();
        Assert.Equal((2, "17"), (proxy.Sources.Reads, _topfeed.LastSnapshot.Answers));
        // TopFeed has not noticed the answer yet and asks the same again.
        await proxy.ContactAsync();
        Assert.Equal((2, "17"), (proxy.Sources.Reads, _topfeed.LastCheckIn.Integrations[0].Answered));
        _topfeed.Order = i => new(i.Key, false, "18", null);
        await proxy.ContactAsync();
        Assert.Equal(3, proxy.Sources.Reads);
        proxy.Worker.ReadNow("vcenter");
        await proxy.ContactAsync();
        await proxy.ContactAsync();
        Assert.Equal(4, proxy.Sources.Reads);
    }

    [Fact]
    public async Task Records_that_could_not_be_sent_are_kept_and_only_what_is_missing_is_sent_again()
    {
        await using var proxy = await StartAsync();
        // Three parts: what does not compress well is large.
        var random = new Random(1);
        proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete([.. TestSources.Machines([.. Enumerable.Range(1, 30)]).Select(m =>
        {
            var bytes = new byte[300_000];
            random.NextBytes(bytes);
            return m with { Fields = new Dictionary<string, FieldValue> { ["hostname"] = new(Convert.ToBase64String(bytes)) } };
        })]));
        var cut = true;
        var has = new HashSet<int>();
        _topfeed.Instead = r =>
        {
            if (r.Path == ProxyProtocol.Snapshots) return FakeTopFeed.Json(HttpStatusCode.OK, new ProxySnapshotAnswer(ProxySnapshotAnswer.Send, [.. Enumerable.Range(0, r.Read<ProxySnapshot>().Parts).Where(n => !has.Contains(n))]));
            if (r.Method != "PUT") return null;
            if (cut && has.Count == 1) throw new HttpRequestException("cut");
            has.Add(int.Parse(r.Path.Split('/')[^1]));
            var parts = _topfeed.LastSnapshot.Parts;
            return FakeTopFeed.Json(HttpStatusCode.OK, has.Count == parts ? new ProxySnapshotAnswer(ProxySnapshotAnswer.Done, []) : new(ProxySnapshotAnswer.Send, [.. Enumerable.Range(0, parts).Where(n => !has.Contains(n))]));
        };
        await proxy.ContactAsync();
        var state = proxy.Worker.StateOf("vcenter");
        Assert.True(state.Waiting);
        Assert.Contains("cannot be reached", state.DeliveryProblem);
        Assert.Null(state.DeliveredAt);
        var (id, parts) = (_topfeed.LastSnapshot.Id, _topfeed.LastSnapshot.Parts);
        Assert.True(parts >= 3, $"{parts} parts");

        cut = false;
        await proxy.ContactAsync();
        state = proxy.Worker.StateOf("vcenter");
        Assert.Equal((false, (string?)null, 1, id), (state.Waiting, state.DeliveryProblem, proxy.Sources.Reads, _topfeed.LastSnapshot.Id));
        Assert.NotNull(state.DeliveredAt);
        // The first part once, the one that was cut twice, the others once.
        Assert.Equal(parts + 1, _topfeed.Requests.Count(r => r.Method == "PUT"));
    }

    [Fact]
    public async Task A_read_that_fails_is_reported_and_tried_again()
    {
        await using var proxy = await StartAsync();
        proxy.Sources.Read = (_, _) => throw new InvalidOperationException("vCenter is down.");
        _topfeed.Order = i => new(i.Key, false, "5", null);
        await proxy.ContactAsync();
        var state = proxy.Worker.StateOf("vcenter");
        Assert.Equal(("vCenter is down.", false), (state.Last!.Error, state.Reading));
        Assert.InRange((state.NextAt!.Value - DateTimeOffset.UtcNow).TotalMinutes, 10, 16);
        await proxy.ContactAsync();
        var said = _topfeed.LastCheckIn.Integrations[0];
        Assert.Equal(("vCenter is down.", "5", 1), (said.Last!.Error, said.Answered, proxy.Sources.Reads));
        Assert.Equal(0, _topfeed.Count(ProxyProtocol.Snapshots));
    }

    [Fact]
    public async Task What_was_read_with_old_settings_is_not_sent()
    {
        await using var proxy = await StartAsync();
        var (started, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        proxy.Sources.Read = async (_, _) =>
        {
            started.TrySetResult();
            await go.Task;
            return SourceFetchResult.Complete(TestSources.Machines(1));
        };
        await proxy.Worker.ContactAsync();
        await started.Task;
        var running = proxy.Worker.WhenIdleAsync();
        // Another contact meanwhile starts nothing twice.
        await proxy.Worker.ContactAsync();
        Assert.Equal(1, proxy.Sources.Reads);
        await proxy.AddAsync(isNew: false, name: "Another vCenter");
        proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete(TestSources.Machines(1, 2, 3)));
        await proxy.ContactAsync();
        go.SetResult();
        await running;
        Assert.Equal((2, 1, 3), (proxy.Sources.Reads, _topfeed.Count(ProxyProtocol.Snapshots) - _topfeed.Requests.Count(r => r.Method == "PUT"), _topfeed.LastSnapshot.Records));
        Assert.Equal(3, proxy.Worker.StateOf("vcenter").Records);
        // One that is deleted is no longer named.
        await proxy.Integrations.DeleteAsync("vcenter", "admin");
        await proxy.ContactAsync();
        Assert.Empty(_topfeed.LastCheckIn.Integrations);
    }

    [Fact]
    public async Task A_proxy_that_was_revoked_drops_what_it_has()
    {
        await using var proxy = await StartAsync();
        _topfeed.Instead = r => r.Path == ProxyProtocol.Snapshots ? throw new HttpRequestException("cut") : null;
        await proxy.ContactAsync();
        Assert.True(proxy.Worker.StateOf("vcenter").Waiting);
        _topfeed.Status = ProxyStatus.Revoked;
        await proxy.ContactAsync();
        Assert.Equal((false, ProxyStatus.Revoked), (proxy.Worker.StateOf("vcenter").Waiting, proxy.Worker.Contact.Status));
        _topfeed.Instead = _ => null;
        await proxy.ContactAsync();
        Assert.Equal((1, 1), (proxy.Sources.Reads, _topfeed.Count(ProxyProtocol.Snapshots)));
        _topfeed.Status = ProxyStatus.Approved;
        await proxy.ContactAsync();
        Assert.Equal(2, proxy.Sources.Reads);
        Assert.NotNull(proxy.Worker.StateOf("vcenter").DeliveredAt);
    }

    [Fact]
    public async Task Refused_records_are_not_sent_again_and_again()
    {
        await using var proxy = await StartAsync();
        _topfeed.Instead = r => r.Path == ProxyProtocol.Snapshots ? FakeTopFeed.Json(HttpStatusCode.OK, new ProxySnapshotAnswer(ProxySnapshotAnswer.Refused, [], "Too many records.")) : null;
        await proxy.ContactAsync();
        await proxy.ContactAsync();
        Assert.Equal((1, "Too many records.", false), (_topfeed.Count(ProxyProtocol.Snapshots), proxy.Worker.StateOf("vcenter").DeliveryProblem, proxy.Worker.StateOf("vcenter").Waiting));
    }

    [Theory]
    [InlineData(200, "text/html", "<html>", "unexpected way (200)")]
    [InlineData(404, "text/html", "x", "no TopFeed that knows integration proxies")]
    [InlineData(302, "text/html", "", "redirect")]
    [InlineData(502, "text/html", "x", "reports an error (502)")]
    [InlineData(403, "text/plain", "Your address may not open this.", "Your address may not open this.")]
    [InlineData(403, "text/html", "x", "unexpected way (403)")]
    [InlineData(200, "application/json", "[]", "unexpected way (200)")]
    [InlineData(200, "application/json", "{\"status\":null}", "unexpected way (200)")]
    public async Task An_answer_that_is_not_TopFeeds_says_what_to_check(int status, string type, string body, string says)
    {
        await using var proxy = await StartAsync();
        _topfeed.Instead = _ => new((HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) };
        await proxy.ContactAsync();
        Assert.Contains(says, proxy.Worker.Contact.Error);
        Assert.Equal((false, 0), (proxy.Worker.Contact.Works, proxy.Sources.Reads));
        _topfeed.Instead = _ => null;
        await proxy.ContactAsync();
        Assert.Equal((true, (string?)null, 1), (proxy.Worker.Contact.Works, proxy.Worker.Contact.Error, proxy.Sources.Reads));
    }

    [Theory]
    [InlineData(ProxyStatus.UpdateProxy)]
    [InlineData(ProxyStatus.UpdateTopFeed)]
    public async Task Versions_that_do_not_fit_are_named_and_nothing_is_sent(string status)
    {
        await using var proxy = await StartAsync();
        _topfeed.Instead = _ => FakeTopFeed.Json(HttpStatusCode.UpgradeRequired, new ProxyAnswer(status));
        await proxy.ContactAsync();
        Assert.Equal((status, (string?)null, false, 0), (proxy.Worker.Contact.Status, proxy.Worker.Contact.Error, proxy.Worker.Contact.Works, proxy.Sources.Reads));
        _topfeed.Instead = _ => null;
        await proxy.ContactAsync();
        Assert.Equal((true, 1), (proxy.Worker.Contact.Works, proxy.Sources.Reads));
    }

    [Fact]
    public async Task Without_an_address_nobody_is_contacted()
    {
        await using var proxy = new ProxyHost(_topfeed);
        await proxy.AddAsync();
        await proxy.ContactAsync();
        Assert.Empty(_topfeed.Requests);
    }

    [Fact]
    public async Task DNS_zones_go_only_to_a_TopFeed_that_takes_them()
    {
        await using var proxy = await StartAsync();
        DnsZone[] zones = [new("ot.example.ch", [new("h1.ot.example.ch", DnsType.A, "10.90.0.1")]), new("plant.example.ch", [])];
        proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete(TestSources.Machines(1, 2)) with { Dns = new(zones, IsComplete: true) });
        await proxy.ContactAsync();
        var s = _topfeed.LastSnapshot;
        Assert.Equal((1, 0, 2), (s.Parts, s.DnsParts, s.Records));
        Assert.Single(_topfeed.Requests, r => r.Method == "PUT");

        _topfeed.TakesDns = true;
        _topfeed.Instead = a => a.Method == "PUT" && a.Path.EndsWith("/0", StringComparison.Ordinal) ? FakeTopFeed.Json(HttpStatusCode.OK, new ProxySnapshotAnswer(ProxySnapshotAnswer.Send, [1])) : null;
        _topfeed.Order = i => new(i.Key, false, "again", null);
        await proxy.ContactAsync();
        s = _topfeed.LastSnapshot;
        Assert.Equal((2, 1, true, 2), (s.Parts, s.DnsParts, s.DnsComplete, s.Records));
        var arrived = ProxyRecords.UnpackZones(_topfeed.Requests.Last(r => r.Method == "PUT").Body);
        Assert.Equal(["ot.example.ch", "plant.example.ch"], arrived.Select(z => z.Name));
        Assert.Equal(zones[0].Entries, arrived[0].Entries);
    }
}
