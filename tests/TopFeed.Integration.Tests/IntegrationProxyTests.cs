using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Alerts;
using TopFeed.Core.Dns;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Proxies;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.Proxies;

namespace TopFeed.Integration.Tests;

/// <summary>TopFeed's side of the integration proxies: registration, what a proxy says about its integrations, and its deliveries.</summary>
[Collection("pipeline")]
public sealed class IntegrationProxyTests
{
    private static readonly SourceKind Kind = SourceKind.VCenter;

    /// <summary>A proxy as TopFeed sees it.</summary>
    private sealed class Proxy(Pipeline p, string name = "OT hall 3")
    {
        public string Secret { get; } = ProxyProtocol.NewSecret();
        public List<ProxyIntegration> Has { get; } = [new() { Key = "vcenter", Type = "VCenter", Name = "vCenter OT", Enabled = true, IntervalMinutes = 30, Settings = new Dictionary<string, string> { ["baseUrl"] = "https://vcenter.ot.example.ch" } }];
        public TimeSpan Ahead { get; set; }
        public IntegrationProxies Service { get; } = p.Services.GetRequiredService<IntegrationProxies>();
        public ProxyHello Hello => new() { Name = name, Hostname = "ot-proxy", ProgramVersion = "0.27.0" };
        public async Task<Guid> IdAsync() => (await Service.FindAsync(Secret))!.Id;

        public async Task<ProxyAnswer> CheckInAsync() => await Service.CheckInAsync(await IdAsync(),
            new() { Name = name, Hostname = "ot-proxy", ProgramVersion = "0.27.0", SentAt = DateTimeOffset.UtcNow + Ahead, Integrations = Has }, "10.20.0.5");

        public async Task<Proxy> ApprovedAsync()
        {
            Assert.Equal(ProxyStatus.Pending, await Service.EnrollAsync(Secret, Hello, "10.20.0.5"));
            await Service.ApproveAsync(await IdAsync(), name, null, "admin");
            Assert.Equal(ProxyStatus.Approved, (await CheckInAsync()).Status);
            return this;
        }

        /// <summary>Sends what a read returned; the answer of the last request.</summary>
        public async Task<(ProxySnapshotAnswer Answer, string? WaitedFor)> SendAsync(IReadOnlyList<SourceRecord> records, Guid? id = null, bool complete = true, DateTimeOffset? readAt = null, string? answers = null, string key = "vcenter")
        {
            var proxyId = await IdAsync();
            var parts = ProxyRecords.Pack(records, partSize: 400);
            var sent = DateTimeOffset.UtcNow + Ahead;
            var s = new ProxySnapshot { Id = id ?? Guid.NewGuid(), Integration = key, SentAt = sent, ReadAt = readAt + Ahead ?? sent, Parts = parts.Count, Records = records.Count, IsComplete = complete, Answers = answers };
            var last = await Service.AnnounceAsync(proxyId, s);
            foreach (var n in last.Answer.Missing) last = await Service.TakePartAsync(proxyId, s.Id, n, parts[n]);
            return last;
        }
    }

    private static List<SourceRecord> Machines(params int[] numbers) => [.. numbers.Select(n => new SourceRecord
    {
        Source = Kind, RecordId = $"vm-{n}", LastSeen = DateTimeOffset.UtcNow, Ids = new() { Hostname = $"ot-{n}", VCenterVmInstanceUuid = $"5000c500-0000-4000-8000-{n:D12}" },
        Fields = new Dictionary<string, FieldValue> { ["hostname"] = new($"ot-{n}") },
    })];

    private const string Id = "ot-hall-3-vcenter";
    private static Task<IntegrationEntity> StoredAsync(Pipeline p, string id = Id) => p.QueryAsync(db => db.Integrations.AsNoTracking().SingleAsync(i => i.Id == id));
    private static Task<List<string>> RecordsAsync(Pipeline p) => p.QueryAsync(db => db.SourceRecords.Where(r => r.IntegrationId == Id && !r.IsDeleted).Select(r => r.RecordId).OrderBy(r => r).ToListAsync());
    private static Task<int> WaitingAsync(Pipeline p) => p.QueryAsync(db => db.ProxySnapshots.CountAsync());

    [Fact]
    public async Task A_proxy_waits_for_an_admin_and_its_integrations_start_in_dry_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = new Proxy(p);
        Assert.Equal(ProxyStatus.Pending, await proxy.Service.EnrollAsync(proxy.Secret, proxy.Hello, "10.20.0.5"));
        Assert.Equal(ProxyStatus.Pending, await proxy.Service.EnrollAsync(proxy.Secret, proxy.Hello, "10.20.0.5"));
        var waiting = Assert.Single(await proxy.Service.ListAsync());
        Assert.Equal(("OT hall 3", ProxyStatus.Pending), (waiting.Name, waiting.Status));
        Assert.DoesNotContain(proxy.Secret, JsonSerializer.Serialize(waiting), StringComparison.OrdinalIgnoreCase);

        // Until then TopFeed takes nothing of what it says.
        Assert.Equal(ProxyStatus.Pending, (await proxy.CheckInAsync()).Status);
        Assert.False(await p.QueryAsync(db => db.Integrations.AnyAsync(i => i.ProxyId != null)));

        await proxy.Service.ApproveAsync(waiting.Id, "OT hall 3", null, "admin");
        var answer = await proxy.CheckInAsync();
        Assert.Equal((ProxyStatus.Approved, "OT hall 3"), (answer.Status, answer.Name));
        Assert.Equal(new ProxyOrder("vcenter", Paused: false), Assert.Single(answer.Integrations));
        var i = await StoredAsync(p);
        Assert.Equal(("vCenter OT", "VCenter", true, true, 30), (i.Name, i.Type, i.Enabled, i.DryRun, i.IntervalMinutes));
        Assert.Contains("https://vcenter.ot.example.ch", i.SettingsJson);

        // TopFeed keeps no setting it has no use for, and nothing that could be a secret.
        proxy.Has[0] = proxy.Has[0] with { Settings = new Dictionary<string, string> { ["baseUrl"] = "https://vcenter.ot.example.ch", ["password"] = "never", ["somethingElse"] = "x" } };
        await proxy.CheckInAsync();
        i = await StoredAsync(p);
        Assert.DoesNotContain("never", i.SettingsJson + i.SecretsProtected);
        Assert.DoesNotContain("somethingElse", i.SettingsJson);

        var audit = await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == IntegrationProxies.AuditArea || a.User == "proxy OT hall 3").Select(a => a.NewValue).ToListAsync());
        Assert.Contains(audit, a => a!.StartsWith("approved", StringComparison.Ordinal));
        Assert.Contains(audit, a => a!.Contains("added in dry run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_delivery_is_used_once_by_the_next_sync_and_counts_from_the_time_it_was_read()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        // Its clock is ten minutes fast.
        var proxy = await new Proxy(p) { Ahead = TimeSpan.FromMinutes(10) }.ApprovedAsync();
        Assert.InRange((await proxy.Service.ListAsync())[0].ClockAheadSeconds, 590, 610);
        var read = DateTimeOffset.UtcNow.AddMinutes(-12);
        var id = Guid.NewGuid();
        Assert.Equal(ProxySnapshotAnswer.Done, (await proxy.SendAsync(Machines(1, 2, 3, 4, 5, 6), id, readAt: read)).Answer.Status);
        Assert.Empty(await RecordsAsync(p));
        Assert.Contains("vCenter OT: 6", (await p.RunAsync()).Summary);
        Assert.Equal(["vm-1", "vm-2", "vm-3", "vm-4", "vm-5", "vm-6"], await RecordsAsync(p));
        var i = await StoredAsync(p);
        Assert.InRange((i.LastSuccessAt!.Value - read).TotalSeconds, -5, 5);
        Assert.Equal((6, 0, (string?)null), (i.LastRecordCount, i.ConsecutiveFailures, i.LastError));
        Assert.Equal(0, await WaitingAsync(p));

        // The proxy did not hear the answer and sends the same again.
        Assert.Equal(ProxySnapshotAnswer.Done, (await proxy.SendAsync(Machines(1, 2, 3, 4, 5, 6), id)).Answer.Status);
        Assert.Equal(0, await WaitingAsync(p));
        Assert.Contains("vCenter OT: nothing new from its integration proxy", (await p.RunAsync()).Summary);
        Assert.Equal(6, (await RecordsAsync(p)).Count);

        // Many records missing in one read stay; missing in the next one too, they go. Runs without a delivery count nothing.
        await proxy.SendAsync(Machines(1, 2, 3));
        Assert.Contains("vCenter OT: 3 records (0 new, 0 changed, 0 deleted, deletion guard active)", (await p.Orchestrator.RunAsync("manual")).Summary);
        for (var n = 0; n < 3; n++) await p.RunAsync();
        Assert.Equal(6, (await RecordsAsync(p)).Count);
        await proxy.SendAsync(Machines(1, 2, 3));
        Assert.Contains("vCenter OT: 3 records (0 new, 0 changed, 3 deleted, deletion guard active)", (await p.Orchestrator.RunAsync("manual")).Summary);
        Assert.Equal(["vm-1", "vm-2", "vm-3"], await RecordsAsync(p));
    }

    [Fact]
    public async Task A_delivery_that_was_cut_off_is_not_used_and_only_the_rest_is_sent_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        var proxyId = await proxy.IdAsync();
        var parts = ProxyRecords.Pack(Machines(1, 2, 3, 4), partSize: 100);
        Assert.Equal(4, parts.Count);
        var now = DateTimeOffset.UtcNow;
        var s = new ProxySnapshot { Id = Guid.NewGuid(), Integration = "vcenter", SentAt = now, ReadAt = now, Parts = 4, Records = 4, IsComplete = true };
        Assert.Equal([0, 1, 2, 3], (await proxy.Service.AnnounceAsync(proxyId, s)).Answer.Missing);
        await proxy.Service.TakePartAsync(proxyId, s.Id, 2, parts[2]);
        await proxy.Service.TakePartAsync(proxyId, s.Id, 0, parts[0]);
        await p.RunAsync();
        Assert.Empty(await RecordsAsync(p));

        // The same part twice, and the last two at the same moment.
        Assert.Equal([1, 3], (await proxy.Service.AnnounceAsync(proxyId, s)).Answer.Missing);
        Assert.Equal([1, 3], (await proxy.Service.TakePartAsync(proxyId, s.Id, 0, parts[0])).Answer.Missing);
        var last = await Task.WhenAll(proxy.Service.TakePartAsync(proxyId, s.Id, 1, parts[1]), proxy.Service.TakePartAsync(proxyId, s.Id, 3, parts[3]));
        Assert.Contains(last, a => a.Answer.Status == ProxySnapshotAnswer.Done);
        await p.RunAsync();
        Assert.Equal(4, (await RecordsAsync(p)).Count);

        // One that starts over makes the one before it worthless.
        await proxy.Service.AnnounceAsync(proxyId, s with { Id = Guid.NewGuid() });
        await proxy.SendAsync(Machines(1, 2, 3, 4, 5));
        Assert.Equal(1, await WaitingAsync(p));
    }

    [Fact]
    public async Task What_does_not_fit_the_integration_is_refused()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        var proxyId = await proxy.IdAsync();
        Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.SendAsync([new SourceRecord { Source = SourceKind.Intune, RecordId = "x" }])).Answer.Status);
        Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.SendAsync(Machines(1), key: "other")).Answer.Status);
        var now = DateTimeOffset.UtcNow;
        var s = new ProxySnapshot { Id = Guid.NewGuid(), Integration = "vcenter", SentAt = now, ReadAt = now, Parts = 1, Records = 2, IsComplete = true };
        await proxy.Service.AnnounceAsync(proxyId, s);
        Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.Service.TakePartAsync(proxyId, s.Id, 0, ProxyRecords.Pack(Machines(1))[0])).Answer.Status);
        foreach (var bad in new[] { s with { Id = Guid.Empty }, s with { Parts = 100_000 }, s with { Records = -1 }, s with { Parts = 0 } })
            Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.Service.AnnounceAsync(proxyId, bad)).Answer.Status);
        // Another proxy cannot finish it.
        var other = await new Proxy(p, "Other").ApprovedAsync();
        await proxy.Service.AnnounceAsync(proxyId, s with { Id = Guid.NewGuid(), Records = 1 });
        var open = await p.QueryAsync(db => db.ProxySnapshots.AsNoTracking().SingleAsync());
        Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.Service.TakePartAsync(await other.IdAsync(), open.Id, 0, ProxyRecords.Pack(Machines(1))[0])).Answer.Status);
        Assert.Null((await p.QueryAsync(db => db.ProxySnapshots.AsNoTracking().SingleAsync())).CompletedAt);
    }

    [Fact]
    public async Task An_empty_delivery_after_records_is_held_back_until_an_admin_accepts_it()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        await proxy.SendAsync(Machines(1, 2));
        await p.RunAsync();
        Assert.Equal(ProxySnapshotAnswer.Done, (await proxy.SendAsync([])).Answer.Status);
        await p.Orchestrator.RunAsync("scheduled");
        Assert.Equal(2, (await RecordsAsync(p)).Count);
        var i = await StoredAsync(p);
        Assert.Equal(1, i.ConsecutiveFailures);
        // Held once, it is not counted again in every run.
        await p.Orchestrator.RunAsync("scheduled");
        await p.Orchestrator.RunAsync("scheduled");
        Assert.Equal(1, (await StoredAsync(p)).ConsecutiveFailures);
        Assert.True(await p.QueryAsync(db => db.ProxySnapshots.AnyAsync(s => s.Held)));
        // A read that returns records again settles it.
        await proxy.SendAsync(Machines(1, 2));
        await p.Orchestrator.RunAsync("scheduled");
        Assert.Equal((0, 0), ((await StoredAsync(p)).ConsecutiveFailures, await WaitingAsync(p)));
    }

    [Fact]
    public async Task Off_in_the_proxy_paused_or_revoked_nothing_is_used_and_the_records_stay()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        await proxy.SendAsync(Machines(1, 2));
        await p.RunAsync();

        async Task UnusedAsync()
        {
            Assert.False((await StoredAsync(p)).Enabled);
            Assert.Equal(0, await WaitingAsync(p));
            Assert.Equal(ProxySnapshotAnswer.Refused, (await proxy.SendAsync(Machines(1, 2, 3))).Answer.Status);
            await p.RunAsync();
            Assert.Equal(2, (await RecordsAsync(p)).Count);
        }

        await proxy.SendAsync(Machines(7));
        proxy.Has[0] = proxy.Has[0] with { Enabled = false };
        await proxy.CheckInAsync();
        Assert.Equal(ProxiedState.Off, (await StoredAsync(p)).ProxyState);
        await UnusedAsync();
        proxy.Has[0] = proxy.Has[0] with { Enabled = true };
        await proxy.CheckInAsync();
        Assert.True((await StoredAsync(p)).Enabled);

        await proxy.SendAsync(Machines(7));
        await proxy.Service.SetAsync(Id, dryRun: true, paused: true, "admin");
        await UnusedAsync();
        Assert.True(Assert.Single((await proxy.CheckInAsync()).Integrations).Paused);
        // On again, the old values are not good enough: the proxy reads at its next contact.
        await proxy.Service.SetAsync(Id, dryRun: false, paused: false, "admin");
        Assert.NotNull(Assert.Single((await proxy.CheckInAsync()).Integrations).Read);
        Assert.False((await StoredAsync(p)).DryRun);
        // What the proxy says never changes the dry run.
        await proxy.CheckInAsync();
        Assert.False((await StoredAsync(p)).DryRun);

        await proxy.SendAsync(Machines(7));
        await proxy.Service.RevokeAsync(await proxy.IdAsync(), "admin");
        Assert.Equal(ProxyStatus.Revoked, (await proxy.CheckInAsync()).Status);
        await UnusedAsync();
        // Approved again, it goes on.
        await proxy.Service.ApproveAsync(await proxy.IdAsync(), "OT hall 3", null, "admin");
        await proxy.CheckInAsync();
        Assert.True((await StoredAsync(p)).Enabled);

        proxy.Has.Clear();
        await proxy.CheckInAsync();
        Assert.Equal(ProxiedState.Removed, (await StoredAsync(p)).ProxyState);
        Assert.Equal(2, (await RecordsAsync(p)).Count);
    }

    [Fact]
    public async Task Sync_now_asks_the_proxy_and_the_answer_starts_the_sync()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        Assert.Null(Assert.Single((await proxy.CheckInAsync()).Integrations).Read);
        await proxy.Service.ReadNowAsync(Id);
        var read = Assert.Single((await proxy.CheckInAsync()).Integrations).Read;
        Assert.NotNull(read);
        // A delivery that was on its way before does not answer it.
        Assert.Null((await proxy.SendAsync(Machines(1))).WaitedFor);
        Assert.Equal(Id, (await proxy.SendAsync(Machines(1, 2), answers: read)).WaitedFor);
        Assert.Null(Assert.Single((await proxy.CheckInAsync()).Integrations).Read);

        // A read that failed is an answer too.
        await proxy.Service.ReadNowAsync(Id);
        read = Assert.Single((await proxy.CheckInAsync()).Integrations).Read;
        proxy.Has[0] = proxy.Has[0] with { Last = new(Guid.NewGuid(), DateTimeOffset.UtcNow, "The password is wrong"), Answered = read };
        Assert.Null(Assert.Single((await proxy.CheckInAsync()).Integrations).Read);
        Assert.Equal("The password is wrong", (await StoredAsync(p)).LastError);
    }

    [Fact]
    public async Task A_failed_read_counts_once_and_a_later_success_clears_it()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        await proxy.SendAsync(Machines(1), readAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        proxy.Has[0] = proxy.Has[0] with { Last = new(Guid.NewGuid(), DateTimeOffset.UtcNow, "Timeout") };
        for (var n = 0; n < 3; n++) await proxy.CheckInAsync();
        Assert.Equal((1, "Timeout"), ((await StoredAsync(p)).ConsecutiveFailures, (await StoredAsync(p)).LastError));
        // The delivery is from before the failure.
        await p.RunAsync();
        Assert.Equal((1, "Timeout"), ((await StoredAsync(p)).ConsecutiveFailures, (await StoredAsync(p)).LastError));
        await Task.Delay(20);
        await proxy.SendAsync(Machines(1));
        await p.RunAsync();
        Assert.Equal((0, (string?)null), ((await StoredAsync(p)).ConsecutiveFailures, (await StoredAsync(p)).LastError));
    }

    [Fact]
    public async Task A_new_installation_goes_on_with_the_integrations_and_records_of_the_old_one()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var old = await new Proxy(p).ApprovedAsync();
        await old.SendAsync(Machines(1, 2));
        await p.RunAsync();
        await old.Service.SetAsync(Id, dryRun: false, paused: false, "admin");

        var next = new Proxy(p, "OT hall 3 new");
        next.Has[0] = next.Has[0] with { Key = "vc" }; // another ID, the same system
        Assert.Equal(ProxyStatus.Pending, await next.Service.EnrollAsync(next.Secret, next.Hello, "10.20.0.6"));
        await next.Service.ApproveAsync(await next.IdAsync(), "OT hall 3", await old.IdAsync(), "admin");
        Assert.Null(await next.Service.FindAsync(old.Secret));
        await next.CheckInAsync();
        var i = await StoredAsync(p);
        Assert.Equal((await next.IdAsync(), "vc", true, false), (i.ProxyId!.Value, i.ProxyKey, i.Enabled, i.DryRun));
        Assert.Equal(1, await p.QueryAsync(db => db.Integrations.CountAsync(x => x.ProxyId != null)));
        Assert.Equal(2, (await RecordsAsync(p)).Count);
    }

    [Fact]
    public async Task What_TopFeed_cannot_take_is_said_on_both_sides()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Services.GetRequiredService<IntegrationStore>().FakeAllowed = false;
        var proxy = new Proxy(p);
        proxy.Has[0] = proxy.Has[0] with { UseFake = true };
        proxy.Has.Add(new() { Key = "new", Type = "SomethingNew", Name = "New", Enabled = true });
        proxy.Has.Add(new() { Key = "desk", Type = "Topdesk", Name = "TOPdesk", Enabled = true });
        proxy.Has.Add(new() { Key = "Not an ID", Type = "VCenter", Name = "x", Enabled = true });
        await proxy.ApprovedAsync();
        var answer = await proxy.CheckInAsync();
        Assert.Equal(["vcenter", "new", "desk"], answer.Integrations.Select(i => i.Key));
        Assert.All(answer.Integrations, i => Assert.NotNull(i.Problem));
        var stored = await StoredAsync(p);
        Assert.Equal((false, false), (stored.Enabled, stored.UseFake));
        Assert.Contains("demo data", stored.ProxyProblem);
        Assert.Equal("Unhealthy", IntegrationHealth.Of(stored, 15, DateTimeOffset.UtcNow));
        Assert.Equal(1, await p.QueryAsync(db => db.Integrations.CountAsync(i => i.ProxyId != null)));
    }

    [Fact]
    public async Task Pages_and_API_cannot_change_what_the_proxy_decides()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = await new Proxy(p).ApprovedAsync();
        var store = p.Services.GetRequiredService<IntegrationStore>();
        var i = await StoredAsync(p);
        i.Name = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(i, new Dictionary<string, string>(), "admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync(Id, "admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await proxy.Service.DeleteAsync(await proxy.IdAsync(), "admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.Service.SetAsync("intune", true, true, "admin"));

        await proxy.SendAsync(Machines(1));
        await p.RunAsync();
        await proxy.Service.RevokeAsync(await proxy.IdAsync(), "admin");
        await proxy.Service.DeleteAsync(await proxy.IdAsync(), "admin");
        Assert.False(await p.QueryAsync(db => db.Integrations.AnyAsync(x => x.ProxyId != null)));
        Assert.Empty(await RecordsAsync(p));
        Assert.Null(await proxy.Service.FindAsync(proxy.Secret));
    }

    [Fact]
    public async Task An_admin_hears_of_a_proxy_that_waits_and_of_one_that_is_silent()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var up = ProxyAlerts.UpSince;
        try
        {
            var proxy = new Proxy(p);
            await proxy.Service.EnrollAsync(proxy.Secret, proxy.Hello, "10.20.0.5");
            Task<AlertEntity?> OpenAsync(AlertType t) => p.QueryAsync(db => db.Alerts.AsNoTracking().FirstOrDefaultAsync(a => a.Type == t.ToString() && a.Status == "open"));
            await p.RunAsync();
            Assert.Contains(ProxyProtocol.Code(ProxyProtocol.Hash(proxy.Secret)), (await OpenAsync(AlertType.ProxyApprovalPending))!.Details);
            await proxy.Service.ApproveAsync(await proxy.IdAsync(), "OT hall 3", null, "admin");
            await proxy.CheckInAsync();
            await p.RunAsync();
            Assert.Null(await OpenAsync(AlertType.ProxyApprovalPending));
            Assert.Null(await OpenAsync(AlertType.ProxySilent));

            await p.QueryAsync(db => db.IntegrationProxies.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastContactAt, DateTimeOffset.UtcNow.AddHours(-2))));
            // TopFeed itself was off until a moment ago.
            ProxyAlerts.UpSince = DateTimeOffset.UtcNow.AddMinutes(-5);
            await p.RunAsync();
            Assert.Null(await OpenAsync(AlertType.ProxySilent));
            ProxyAlerts.UpSince = DateTimeOffset.UtcNow.AddHours(-3);
            await p.RunAsync();
            Assert.Contains("vCenter OT", (await OpenAsync(AlertType.ProxySilent))!.Details);
            await proxy.CheckInAsync();
            await p.RunAsync();
            Assert.Null(await OpenAsync(AlertType.ProxySilent));
        }
        finally { ProxyAlerts.UpSince = up; }
    }

    // ---------- through the whole application ----------

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient http, HttpMethod method, string path, string? secret, HttpContent? body = null, string from = "10.20.0.5", int version = ProxyProtocol.Version, params (string, string)[] headers)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Add(AppHost.AddressHeader, from);
        if (secret is not null) request.Headers.Add(ProxyProtocol.SecretHeader, secret);
        request.Headers.Add(ProxyProtocol.VersionHeader, version.ToString());
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        using var answer = await http.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        return (answer.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    [Fact]
    public async Task The_answers_over_HTTP_say_where_the_proxy_stands()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await AppHost.StartAsync(p);
        using var http = host.Browser();
        var secret = ProxyProtocol.NewSecret();
        JsonContent CheckIn() => JsonContent.Create(new ProxyCheckIn { Name = "OT", SentAt = DateTimeOffset.UtcNow, Integrations = [new() { Key = "vcenter", Type = "VCenter", Name = "vCenter", Enabled = true }] }, options: ProxyProtocol.JsonOptions);
        JsonContent Hello() => JsonContent.Create(new ProxyHello { Name = "OT" }, options: ProxyProtocol.JsonOptions);
        async Task<(HttpStatusCode, string?)> AskAsync(string path, string? s, HttpContent body, int version = ProxyProtocol.Version)
        {
            var (status, json) = await SendAsync(http, HttpMethod.Post, path, s, body, version: version);
            return (status, json.ValueKind == JsonValueKind.Object && json.TryGetProperty("status", out var v) ? v.ToString() : null);
        }

        Assert.Equal((HttpStatusCode.Unauthorized, ProxyStatus.Unknown), await AskAsync(ProxyProtocol.CheckIn, secret, CheckIn()));
        Assert.Equal((HttpStatusCode.Unauthorized, ProxyStatus.Unknown), await AskAsync(ProxyProtocol.CheckIn, null, CheckIn()));
        Assert.Equal(HttpStatusCode.BadRequest, (await AskAsync(ProxyProtocol.Enroll, "short", Hello())).Item1);
        Assert.Equal((HttpStatusCode.UpgradeRequired, ProxyStatus.UpdateTopFeed), await AskAsync(ProxyProtocol.Enroll, secret, Hello(), version: 99));
        Assert.Equal((HttpStatusCode.UpgradeRequired, ProxyStatus.UpdateProxy), await AskAsync(ProxyProtocol.Enroll, secret, Hello(), version: 0));
        Assert.Equal((HttpStatusCode.Accepted, ProxyStatus.Pending), await AskAsync(ProxyProtocol.Enroll, secret, Hello()));
        Assert.Equal((HttpStatusCode.Accepted, ProxyStatus.Pending), await AskAsync(ProxyProtocol.CheckIn, secret, CheckIn()));
        Assert.Equal((HttpStatusCode.Accepted, ProxyStatus.Pending), await AskAsync(ProxyProtocol.Snapshots, secret, JsonContent.Create(new ProxySnapshot())));
        Assert.Equal(HttpStatusCode.BadRequest, (await AskAsync(ProxyProtocol.CheckIn, secret, new StringContent("""{"name":null}"""))).Item1);

        var proxies = host.Services.GetRequiredService<IntegrationProxies>();
        var id = (await proxies.FindAsync(secret))!.Id;
        await proxies.ApproveAsync(id, "OT", null, "admin");
        Assert.Equal((HttpStatusCode.OK, ProxyStatus.Approved), await AskAsync(ProxyProtocol.CheckIn, secret, CheckIn()));

        var part = Assert.Single(ProxyRecords.Pack(Machines(1, 2)));
        var now = DateTimeOffset.UtcNow;
        var s = new ProxySnapshot { Id = Guid.NewGuid(), Integration = "vcenter", SentAt = now, ReadAt = now, Parts = 1, Records = 2, IsComplete = true };
        Assert.Equal((HttpStatusCode.OK, ProxySnapshotAnswer.Send), await AskAsync(ProxyProtocol.Snapshots, secret, JsonContent.Create(s, options: ProxyProtocol.JsonOptions)));
        var (sent, done) = await SendAsync(http, HttpMethod.Put, $"{ProxyProtocol.Snapshots}/{s.Id}/parts/0", secret, new ByteArrayContent(part));
        Assert.Equal((HttpStatusCode.OK, ProxySnapshotAnswer.Done), (sent, done.GetProperty("status").GetString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(http, HttpMethod.Put, $"{ProxyProtocol.Snapshots}/{s.Id}/parts/0", ProxyProtocol.NewSecret(), new ByteArrayContent(part))).Status);

        await proxies.RevokeAsync(id, "admin");
        Assert.Equal((HttpStatusCode.Forbidden, ProxyStatus.Revoked), await AskAsync(ProxyProtocol.CheckIn, secret, CheckIn()));
        Assert.Equal((HttpStatusCode.Forbidden, ProxyStatus.Revoked), await AskAsync(ProxyProtocol.Snapshots, secret, JsonContent.Create(s, options: ProxyProtocol.JsonOptions)));
        Assert.Equal((HttpStatusCode.Forbidden, ProxyStatus.Revoked), await AskAsync(ProxyProtocol.Enroll, secret, Hello()));
    }

    [Fact]
    public async Task A_push_agent_behind_a_proxy_works_like_any_other()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await AppHost.StartAsync(p);
        using var http = host.Browser();
        var secret = ProxyProtocol.NewSecret();
        var proxies = host.Services.GetRequiredService<IntegrationProxies>();
        await proxies.EnrollAsync(secret, new() { Name = "OT" }, "10.20.0.5");
        var id = (await proxies.FindAsync(secret))!.Id;
        var agent = Guid.NewGuid();
        var own = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        JsonContent Enrol() => JsonContent.Create(new { agent_id = agent, secret = own, hostname = "OT-PC-1", serial_number = "OTSER0001" });
        const string via = ProxyProtocol.Agents;
        (string, string) address = (ProxyProtocol.AgentAddressHeader, "192.168.77.21");

        // Not approved yet: the agent must not take it for a refusal of its own credential.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(http, HttpMethod.Post, via + "/api/v1/agent/enroll", secret, Enrol(), headers: address)).Status);
        await proxies.ApproveAsync(id, "OT", null, "admin");
        await proxies.CheckInAsync(id, new() { Name = "OT", SentAt = DateTimeOffset.UtcNow, PassesOnAgents = true, AgentAddress = "https://ot-proxy.example.ch:8443/" }, "10.20.0.5");
        // The rules for push agents do not count for the ones behind the proxy, the rule for the proxy does.
        await host.SetAsync(new NetworkAccessConfig { Enabled = true, Rules = { [AccessArea.Web] = new() { Mode = AccessMode.Listed, Addresses = ["10.0.10.5"] }, [AccessArea.Agents] = new() { Mode = AccessMode.Nobody }, [AccessArea.Proxies] = new() { Mode = AccessMode.Listed, Addresses = ["10.20.0.5"] } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(http, HttpMethod.Post, "/api/v1/agent/enroll", null, Enrol())).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(http, HttpMethod.Post, via + "/api/v1/agent/enroll", secret, Enrol(), from: "10.20.0.6", headers: address)).Status);

        var (enrolled, body) = await SendAsync(http, HttpMethod.Post, via + "/api/v1/agent/enroll", secret, Enrol(), headers: address);
        Assert.Equal((HttpStatusCode.OK, "pending"), (enrolled, body.GetProperty("status").GetString()));
        var stored = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.AgentId == agent.ToString()));
        Assert.Equal(("192.168.77.21", (Guid?)id), (stored.RemoteIp, stored.ProxyId));
        var (checkedIn, answer) = await SendAsync(http, HttpMethod.Post, via + "/api/v1/agent/checkin", secret, new StringContent("{}"), headers: [address, ("X-Agent-Id", agent.ToString()), ("X-Agent-Secret", own)]);
        Assert.Equal((HttpStatusCode.OK, "pending_approval"), (checkedIn, answer.GetProperty("status").GetString()));

        // The script names the proxy as its server.
        using var download = new HttpRequestMessage(HttpMethod.Get, via + "/agent/unix");
        download.Headers.Add(AppHost.AddressHeader, "10.20.0.5");
        download.Headers.Add(ProxyProtocol.SecretHeader, secret);
        using var script = await http.SendAsync(download);
        Assert.Contains("https://ot-proxy.example.ch:8443", await script.Content.ReadAsStringAsync());

        // Nothing else of TopFeed is behind this address, also not with another way to write it.
        foreach (var path in new[] { "/", "/login", "/api/v1/admin/run", "/api/v1/proxy/checkin", "/health/ready", "/agent", "/api/v1/agent/extensions/..%2Flogin", "//agent/unix", "/agent/unix/", "/agent/../login" })
        {
            var ctx = await host.Server.SendAsync(c =>
            {
                (c.Request.Method, c.Request.Scheme, c.Request.Host, c.Request.Path) = ("GET", "https", new Microsoft.AspNetCore.Http.HostString("localhost"), via + path);
                c.Request.Headers[AppHost.AddressHeader] = "10.20.0.5";
                c.Request.Headers[ProxyProtocol.SecretHeader] = secret;
            });
            Assert.Equal((path, 404), (path, ctx.Response.StatusCode));
        }
        await proxies.RevokeAsync(id, "admin");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(http, HttpMethod.Post, via + "/api/v1/agent/checkin", secret, new StringContent("{}"), headers: address)).Status);
    }

    [Fact]
    public async Task DNS_zones_come_with_a_delivery_and_stay_when_one_has_none()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var proxy = new Proxy(p);
        proxy.Has.Clear();
        proxy.Has.Add(new() { Key = "dc", Type = "ActiveDirectory", Name = "AD OT", Enabled = true, IntervalMinutes = 60, Settings = new Dictionary<string, string> { ["readDns"] = "true" } });
        await proxy.ApprovedAsync();
        Assert.True((await proxy.CheckInAsync()).TakesDns);
        const string ad = "ot-hall-3-dc";
        Assert.Contains("readDns", (await StoredAsync(p, ad)).SettingsJson);
        var computer = new SourceRecord
        {
            Source = SourceKind.ActiveDirectory, RecordId = Guid.NewGuid().ToString(), LastSeen = DateTimeOffset.UtcNow, Ids = new() { Hostname = "ot-1" },
            Fields = new Dictionary<string, FieldValue> { ["hostname"] = new("ot-1") },
        };
        List<DnsZone> zones =
        [
            new("ot.example.ch", [.. Enumerable.Range(0, 2500).Select(n => new DnsEntry($"h{n}.ot.example.ch", DnsType.A, $"10.90.{n / 250}.{n % 250 + 1}"))]),
            new("plant.example.ch", [new("historian.plant.example.ch", DnsType.CNAME, "h1.ot.example.ch")]),
        ];

        async Task<(ProxySnapshotAnswer Answer, string? WaitedFor)> SendAsync(DnsReading? dns, int dnsParts = -1)
        {
            var id = await proxy.IdAsync();
            var records = ProxyRecords.Pack([computer]);
            var read = dns is null ? [] : ProxyRecords.PackZones(dns.Zones, partSize: 20_000);
            byte[][] parts = [.. records, .. read];
            var s = new ProxySnapshot
            {
                Id = Guid.NewGuid(), Integration = "dc", SentAt = DateTimeOffset.UtcNow, ReadAt = DateTimeOffset.UtcNow, Parts = parts.Length,
                DnsParts = dnsParts < 0 ? read.Count : dnsParts, DnsComplete = dns?.IsComplete == true, Records = 1, IsComplete = true,
            };
            var last = await proxy.Service.AnnounceAsync(id, s);
            foreach (var n in last.Answer.Missing) last = await proxy.Service.TakePartAsync(id, s.Id, n, parts[n]);
            return last;
        }
        Task<Dictionary<string, int>> Stored() => p.QueryAsync(async db => (await db.DnsZones.AsNoTracking().Where(z => z.IntegrationId == ad).ToListAsync()).ToDictionary(z => z.Zone, z => Json.Read<List<DnsEntry>>(z.EntriesJson).Count));

        Assert.Equal(ProxySnapshotAnswer.Done, (await SendAsync(new(zones, IsComplete: true))).Answer.Status);
        await p.RunAsync();
        Assert.Equal(new() { ["ot.example.ch"] = 2500, ["plant.example.ch"] = 1 }, await Stored());
        Assert.Equal(1, await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.IntegrationId == ad && !r.IsDeleted)));

        // A proxy of before sends none: what is known stays. The same for a zone that could not be read this time.
        Assert.Equal(ProxySnapshotAnswer.Done, (await SendAsync(null)).Answer.Status);
        await p.RunAsync();
        Assert.Equal(2, (await Stored()).Count);
        await SendAsync(new([zones[1]], IsComplete: false));
        await p.RunAsync();
        Assert.Equal(2, (await Stored()).Count);
        await SendAsync(new([zones[1]], IsComplete: true));
        await p.RunAsync();
        Assert.Equal(["plant.example.ch"], (await Stored()).Keys);

        // More parts with zones than parts is no delivery.
        Assert.Equal(ProxySnapshotAnswer.Refused, (await SendAsync(new(zones, IsComplete: true), dnsParts: 99)).Answer.Status);
    }
}
