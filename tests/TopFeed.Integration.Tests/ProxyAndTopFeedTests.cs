using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Proxies;
using TopFeed.Proxy.Tests;
using TopFeed.Sources.Proxies;

namespace TopFeed.Integration.Tests;

/// <summary>The proxy and TopFeed, both as whole programs. Only the network between them is the test's.</summary>
[Collection("pipeline")]
public sealed class ProxyAndTopFeedTests
{
    /// <summary>The line between the two. It can be cut before a request or after it, when the answer gets lost.</summary>
    private sealed class Line(HttpMessageHandler topfeed) : DelegatingHandler(topfeed)
    {
        public Func<HttpRequestMessage, bool> CutBefore { get; set; } = _ => false;
        public Func<HttpRequestMessage, bool> CutAfter { get; set; } = _ => false;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (CutBefore(request)) throw new HttpRequestException("cut");
            request.Headers.Remove(AppHost.AddressHeader);
            request.Headers.Add(AppHost.AddressHeader, "10.20.0.5");
            var answer = await base.SendAsync(request, ct);
            if (!CutAfter(request)) return answer;
            answer.Dispose();
            throw new HttpRequestException("cut");
        }
    }

    private sealed class Both(Pipeline p, AppHost topfeed) : IAsyncDisposable
    {
        public Pipeline P => p;
        public AppHost TopFeed => topfeed;
        public Line Line { get; private set; } = null!;
        public ProxyHost Proxy { get; private set; } = null!;
        public IntegrationProxies Service => topfeed.Services.GetRequiredService<IntegrationProxies>();

        public static async Task<Both> StartAsync()
        {
            var p = await Pipeline.CreateAsync(live: true);
            var both = new Both(p, await AppHost.StartAsync(p));
            both.NewProxy();
            await both.Proxy.ConnectAsync();
            await both.Proxy.AddAsync();
            return both;
        }

        /// <summary>A proxy that has nothing yet, or goes on with a data folder.</summary>
        public void NewProxy(string? data = null) => Proxy = new ProxyHost(Line = new Line(topfeed.Server.CreateHandler()), data);

        public async Task RestartProxyAsync()
        {
            Proxy.KeepData = true;
            await Proxy.DisposeAsync();
            NewProxy(Proxy.Data);
        }

        public async Task<IntegrationProxyEntity> InTopFeedAsync() => (await Service.FindAsync(Proxy.Connection.Secret))!;

        public async Task ApproveAsync(string name = "OT hall 3", Guid? replaces = null)
        {
            await Proxy.ContactAsync();
            Assert.Equal(ProxyStatus.Pending, Proxy.Worker.Contact.Status);
            await Service.ApproveAsync((await InTopFeedAsync()).Id, name, replaces, "admin");
            await Proxy.ContactAsync();
            Assert.Equal((ProxyStatus.Approved, name), (Proxy.Worker.Contact.Status, Proxy.Worker.Contact.NameInTopFeed));
        }

        /// <summary>A sync run. TopFeed starts one itself for what it asked the proxy to read now: then this one waits for its turn.</summary>
        public async Task SyncAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var run = await p.Orchestrator.RunAsync("manual");
            for (; run.Status == "skipped"; run = await p.Orchestrator.RunAsync("manual")) await Task.Delay(100, limit.Token);
            Assert.Equal("ok", run.Status);
        }

        public Task<IntegrationEntity> StoredAsync() => p.QueryAsync(db => db.Integrations.AsNoTracking().SingleAsync(i => i.ProxyId != null));
        public Task<List<string>> RecordsAsync() => p.QueryAsync(db => db.SourceRecords.Where(r => r.IntegrationId == "ot-hall-3-vcenter" && !r.IsDeleted).Select(r => r.RecordId).OrderBy(r => r).ToListAsync());
        public Task<int> DeliveriesAsync() => p.QueryAsync(db => db.ProxySnapshots.CountAsync());

        public async ValueTask DisposeAsync()
        {
            await Proxy.DisposeAsync();
            await topfeed.DisposeAsync();
            await p.DisposeAsync();
        }
    }

    [Fact]
    public async Task From_the_first_contact_to_the_records_and_back()
    {
        await using var both = await Both.StartAsync();
        var proxy = both.Proxy;
        await both.ApproveAsync();
        // Both sides show the same code.
        Assert.Equal(ProxyProtocol.Code(ProxyProtocol.Hash(proxy.Connection.Secret!)), ProxyProtocol.Code((await both.InTopFeedAsync()).SecretHash));
        Assert.NotNull(proxy.Worker.StateOf("vcenter").DeliveredAt);
        var stored = await both.StoredAsync();
        Assert.Equal(("ot-hall-3-vcenter", "vCenter OT", true, ProxiedState.On), (stored.Id, stored.Name, stored.DryRun, stored.ProxyState));
        await both.SyncAsync();
        Assert.Equal(["vm-1", "vm-2"], await both.RecordsAsync());

        // Read now, from TopFeed.
        proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete(TestSources.Machines(1, 2, 3)));
        await both.Service.ReadNowAsync(stored.Id);
        await proxy.ContactAsync();
        await both.SyncAsync();
        Assert.Equal((2, 3), (proxy.Sources.Reads, (await both.RecordsAsync()).Count));
        await proxy.ContactAsync();
        Assert.Equal(2, proxy.Sources.Reads);

        // Paused in TopFeed, then switched off in the proxy. The records stay.
        await both.Service.SetAsync(stored.Id, dryRun: false, paused: true, "admin");
        await proxy.ContactAsync();
        proxy.Worker.ReadNow("vcenter");
        await proxy.ContactAsync();
        Assert.Equal((true, 2), (proxy.Worker.StateOf("vcenter").Paused, proxy.Sources.Reads));
        await both.Service.SetAsync(stored.Id, dryRun: false, paused: false, "admin");
        await proxy.Integrations.SetEnabledAsync("vcenter", false, "admin");
        await proxy.ContactAsync();
        Assert.Equal((ProxiedState.Off, false, false), ((await both.StoredAsync()).ProxyState, (await both.StoredAsync()).DryRun, (await both.StoredAsync()).Paused));
        await both.SyncAsync();
        Assert.Equal((2, 3), (proxy.Sources.Reads, (await both.RecordsAsync()).Count));

        await both.Service.RevokeAsync((await both.InTopFeedAsync()).Id, "admin");
        await proxy.Integrations.SetEnabledAsync("vcenter", true, "admin");
        await proxy.ContactAsync();
        await proxy.ContactAsync();
        Assert.Equal((ProxyStatus.Revoked, 2, 0), (proxy.Worker.Contact.Status, proxy.Sources.Reads, await both.DeliveriesAsync()));
    }

    [Fact]
    public async Task A_cut_connection_and_a_restart_lose_and_double_nothing()
    {
        await using var both = await Both.StartAsync();
        // The answer to the last part gets lost: TopFeed has everything, the proxy does not know.
        both.Line.CutAfter = r => r.Method == HttpMethod.Put;
        await both.ApproveAsync();
        Assert.True(both.Proxy.Worker.StateOf("vcenter").Waiting);
        Assert.Equal(1, await both.DeliveriesAsync());
        await both.SyncAsync();
        Assert.Equal(["vm-1", "vm-2"], await both.RecordsAsync());
        both.Line.CutAfter = _ => false;
        await both.Proxy.ContactAsync();
        Assert.Equal((false, 1, 0), (both.Proxy.Worker.StateOf("vcenter").Waiting, both.Proxy.Sources.Reads, await both.DeliveriesAsync()));

        // Read while TopFeed cannot be reached, then the proxy is restarted: it reads again and sends that.
        both.Line.CutBefore = r => r.RequestUri!.AbsolutePath.StartsWith(ProxyProtocol.Snapshots, StringComparison.Ordinal);
        both.Proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete(TestSources.Machines(1, 2, 3)));
        both.Proxy.Worker.ReadNow("vcenter");
        await both.Proxy.ContactAsync();
        Assert.True(both.Proxy.Worker.StateOf("vcenter").Waiting);
        await both.RestartProxyAsync();
        both.Proxy.Sources.Read = (_, _) => Task.FromResult(SourceFetchResult.Complete(TestSources.Machines(1, 2, 3, 4)));
        await both.Proxy.ContactAsync();
        Assert.Equal((ProxyStatus.Approved, 1), (both.Proxy.Worker.Contact.Status, both.Proxy.Sources.Reads));
        await both.SyncAsync();
        Assert.Equal(["vm-1", "vm-2", "vm-3", "vm-4"], await both.RecordsAsync());
        Assert.Single(await both.Service.ListAsync());
    }

    [Fact]
    public async Task A_proxy_that_is_installed_anew_takes_the_place_of_the_old_one()
    {
        await using var both = await Both.StartAsync();
        await both.ApproveAsync();
        await both.SyncAsync();
        var before = await both.StoredAsync();
        await both.Service.SetAsync(before.Id, dryRun: false, paused: false, "admin");
        var old = both.Proxy;
        await using (old)
        {
            var oldId = (await both.InTopFeedAsync()).Id;
            both.NewProxy();
            await both.Proxy.ConnectAsync("New server");
            await both.Proxy.AddAsync();
            await both.ApproveAsync(replaces: oldId);
            var after = await both.StoredAsync();
            Assert.Equal((before.Id, false), (after.Id, after.DryRun));
            Assert.Equal((await both.InTopFeedAsync()).Id, after.ProxyId);
            await both.SyncAsync();
            Assert.Equal(["vm-1", "vm-2"], await both.RecordsAsync());
            // The old one is still running somewhere.
            await old.ContactAsync();
            Assert.False(old.Worker.Contact.Works);
            Assert.Equal(before.Id, (await both.StoredAsync()).Id);
        }
    }

    [Fact]
    public async Task A_push_agent_talks_to_the_proxy_as_if_it_was_TopFeed()
    {
        await using var both = await Both.StartAsync();
        await both.Proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch:8443", "admin");
        await both.ApproveAsync();
        using var http = both.Proxy.Browser();
        var (id, own) = (Guid.NewGuid().ToString(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        async Task<(HttpStatusCode Status, string Body, bool Signed)> AskAsync(HttpMethod method, string path, object? body = null, bool signedIn = true)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Add(ProxyHost.AddressHeader, "192.168.77.21");
            if (signedIn)
            {
                request.Headers.Add("X-Agent-Id", id);
                request.Headers.Add("X-Agent-Secret", own);
            }
            using var answer = await http.SendAsync(request);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync(), answer.Headers.Contains("X-TopFeed-Signature"));
        }

        var script = await AskAsync(HttpMethod.Get, "/agent/unix", signedIn: false);
        Assert.Equal(HttpStatusCode.OK, script.Status);
        Assert.Contains("https://proxy.ot.example.ch:8443", script.Body);
        var enrolled = await AskAsync(HttpMethod.Post, "/api/v1/agent/enroll", new { agent_id = id, secret = own, hostname = "OT-PC-1", serial_number = "OTSER0001" }, signedIn: false);
        Assert.Equal((HttpStatusCode.OK, "pending"), (enrolled.Status, JsonDocument.Parse(enrolled.Body).RootElement.GetProperty("status").GetString()));
        var stored = await both.P.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.AgentId == id));
        Assert.Equal(("192.168.77.21", (Guid?)(await both.InTopFeedAsync()).Id), (stored.RemoteIp, stored.ProxyId));
        await both.TopFeed.Services.GetRequiredService<TopFeed.Infrastructure.Sync.AgentEnrollmentService>().ApproveAsync(stored.Id, "admin", createAsset: true);
        var checkedIn = await AskAsync(HttpMethod.Post, "/api/v1/agent/checkin", new { });
        Assert.Equal((HttpStatusCode.OK, true), (checkedIn.Status, checkedIn.Signed));
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(HttpMethod.Get, "/api/v1/agent/extensions/unknown")).Status);
        Assert.Equal("192.168.77.21", Assert.Single(both.Proxy.Services.GetRequiredService<TopFeed.Proxy.Agents.AgentForwarder>().Seen).Address);

        // TopFeed is away for a while: the agent keeps its credential and tries again.
        both.Line.CutBefore = _ => true;
        Assert.Equal(HttpStatusCode.BadGateway, (await AskAsync(HttpMethod.Post, "/api/v1/agent/checkin", new { })).Status);
        both.Line.CutBefore = _ => false;
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(HttpMethod.Post, "/api/v1/agent/checkin", new { })).Status);
    }
}
