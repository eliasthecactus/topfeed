using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Host.Jobs;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>Who may open which part of TopFeed, by address: the rules alone.</summary>
public sealed class NetworkAccessRuleTests
{
    [Theory]
    [InlineData("10.0.10.5", "10.0.10.5/32")]
    [InlineData("  10.0.10.0/24   Admins, 2nd floor ", "10.0.10.0/24")]
    [InlineData("10.0.10.7/24", "10.0.10.0/24")]
    [InlineData("::ffff:10.0.10.5", "10.0.10.5/32")]
    [InlineData("fd12:3456::1/48", "fd12:3456::/48")]
    [InlineData("fe80::1%4", "fe80::1/128")]
    [InlineData("0.0.0.0/0", null)]
    [InlineData("::/0", null)]
    [InlineData("0.0.0.0", null)]
    [InlineData("10", null)]            // .NET reads 0.0.0.10
    [InlineData("10.0.10.010", null)]   // and this as octal
    [InlineData("10.0.10.0/33", null)]
    [InlineData("10.0.10.0/-1", null)]
    [InlineData("10.0.10.0/24/1", null)]
    [InlineData("admin-pc.example.ch", null)]
    [InlineData("", null)]
    public void Entries_are_addresses_or_networks(string entry, string? network)
    {
        Assert.Equal(network, NetworkAddress.Read(entry, out var problem)?.ToString());
        Assert.Equal(network is null, problem is not null);
    }

    private static NetworkAccessConfig Rules(params (AccessArea Area, AccessMode Mode, string[] Addresses)[] rules) =>
        new() { Enabled = true, Rules = rules.ToDictionary(r => r.Area, r => new AccessRule { Mode = r.Mode, Addresses = [.. r.Addresses] }) };

    private static bool Allows(NetworkAccessConfig config, AccessArea area, string address, SenderKind kind = SenderKind.Client) =>
        NetworkAccess.Allows(config, area, new Sender(address, kind));

    [Fact]
    public void Each_part_follows_its_own_rule_or_that_of_the_web_interface()
    {
        var config = Rules((AccessArea.Web, AccessMode.Listed, ["10.0.10.0/24 Admins"]), (AccessArea.Dashboards, AccessMode.Listed, ["10.0.20.5"]), (AccessArea.Assistants, AccessMode.Nobody, []));
        Assert.True(Allows(config, AccessArea.Web, "10.0.10.99"));
        Assert.False(Allows(config, AccessArea.Web, "10.0.11.1"));
        // Not said: the card like the web interface; agents and monitoring stay open, so devices are not cut off.
        Assert.True(Allows(config, AccessArea.Card, "10.0.10.99"));
        Assert.False(Allows(config, AccessArea.Card, "10.0.11.1"));
        Assert.True(Allows(config, AccessArea.Agents, "203.0.113.7"));
        Assert.True(Allows(config, AccessArea.Monitoring, "203.0.113.7"));
        // An own list replaces the one of the web interface.
        Assert.True(Allows(config, AccessArea.Dashboards, "10.0.20.5"));
        Assert.False(Allows(config, AccessArea.Dashboards, "10.0.10.99"));
        Assert.False(Allows(config, AccessArea.Assistants, "10.0.10.99"));
        // Unknown address: only where everyone may.
        Assert.False(Allows(config, AccessArea.Web, ""));
        Assert.True(Allows(config, AccessArea.Agents, ""));
        // Switched off, nothing counts.
        Assert.All(Enum.GetValues<AccessArea>(), a => Assert.True(Allows(config with { Enabled = false }, a, "203.0.113.7")));
        Assert.All(Enum.GetValues<AccessArea>(), a => Assert.True(Allows(new NetworkAccessConfig(), a, "203.0.113.7")));
    }

    [Theory]
    [InlineData(SenderKind.ContainerGateway)]
    [InlineData(SenderKind.UntrustedProxy)]
    [InlineData(SenderKind.SilentProxy)]
    public void An_address_that_stands_for_many_people_counts_only_when_it_is_named_itself(SenderKind kind)
    {
        Assert.True(Allows(Rules((AccessArea.Web, AccessMode.Listed, ["172.16.0.0/12"])), AccessArea.Web, "172.30.50.1"));
        Assert.False(Allows(Rules((AccessArea.Web, AccessMode.Listed, ["172.16.0.0/12", "172.30.50.0/24"])), AccessArea.Web, "172.30.50.1", kind));
        Assert.True(Allows(Rules((AccessArea.Web, AccessMode.Listed, ["172.30.50.1"])), AccessArea.Web, "172.30.50.1", kind));
    }

    [Fact]
    public void The_health_check_of_the_container_always_works_and_nothing_else_does_from_there()
    {
        var closed = Rules((AccessArea.Web, AccessMode.Listed, ["10.0.10.5"]), (AccessArea.Monitoring, AccessMode.Nobody, []));
        Assert.True(Allows(closed, AccessArea.Monitoring, "127.0.0.1"));
        Assert.True(Allows(closed, AccessArea.Monitoring, "::1"));
        Assert.True(Allows(closed, AccessArea.Monitoring, "127.0.0.1", SenderKind.SilentProxy));
        // What a proxy next to TopFeed passes on is no check of the container.
        Assert.False(Allows(closed, AccessArea.Monitoring, "127.0.0.1", SenderKind.UntrustedProxy));
        Assert.False(Allows(closed, AccessArea.Monitoring, "10.0.10.5"));
        Assert.False(Allows(closed, AccessArea.Web, "127.0.0.1"));
    }

    [Fact]
    public void Rules_that_cannot_work_are_not_saved()
    {
        Assert.Null(NetworkAccess.Check(new NetworkAccessConfig()));
        Assert.Contains("Web interface: add at least one address", NetworkAccess.Check(new NetworkAccessConfig { Enabled = true }));
        Assert.Contains("Choose \"Everyone\"", NetworkAccess.Check(Rules((AccessArea.Web, AccessMode.Listed, ["0.0.0.0/0"]))));
        Assert.Contains("Card inside TOPdesk: \"desk.example.ch\"", NetworkAccess.Check(Rules((AccessArea.Web, AccessMode.Everyone, []), (AccessArea.Card, AccessMode.Listed, ["desk.example.ch"]))));
        Assert.Null(NetworkAccess.Check(Rules((AccessArea.Web, AccessMode.Listed, ["10.0.10.0/24 Admins"]))));
    }
}

/// <summary>The same through the whole application.</summary>
[Collection("pipeline")]
public sealed class NetworkAccessTests
{
    private const string AddressHeader = "X-Test-Address";

    private sealed class Host(string connectionString) : WebApplicationFactory<Program>
    {
        private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

        /// <summary>The test server has no connections, so the address of the sender comes from a header.</summary>
        private sealed class AddressFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use((ctx, go) =>
                {
                    if (ctx.Request.Headers.TryGetValue(AddressHeader, out var address)) ctx.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
                    return go(ctx);
                });
                next(app);
            };
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("DataProtection:KeyDirectory", _keys);
            builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
            builder.ConfigureTestServices(s =>
            {
                s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService)));
                s.AddSingleton<IStartupFilter, AddressFilter>();
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Directory.Delete(_keys, recursive: true);
        }

        public HttpClient Browser(string scheme = "https") => CreateClient(new() { BaseAddress = new Uri(scheme + "://localhost"), AllowAutoRedirect = false });
        public NetworkAccess Access => Services.GetRequiredService<NetworkAccess>();

        public async Task SetAsync(NetworkAccessConfig config)
        {
            await Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.NetworkAccess, config, "test");
            await Access.ReloadAsync();
        }
    }

    private static async Task<Host> StartAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        return new Host(db.Database.GetConnectionString()!);
    }

    /// <summary>True when the rules refused the request; any other answer means it got past them.</summary>
    private static async Task<bool> RefusedAsync(HttpClient browser, string request, string from, params (string Name, string Value)[] headers)
    {
        var parts = request.Split(' ');
        using var message = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
        message.Headers.Add(AddressHeader, from);
        foreach (var (name, value) in headers) message.Headers.Add(name, value);
        using var answer = await browser.SendAsync(message);
        return answer.StatusCode == HttpStatusCode.Forbidden && (await answer.Content.ReadAsStringAsync()).StartsWith("This part of TopFeed is not open", StringComparison.Ordinal);
    }

    private static readonly (AccessArea Area, string[] Requests)[] Parts =
    [
        // "/agent" is a page, "/agent/windows" is not; what does not exist and what has no endpoint is the web interface.
        (AccessArea.Web, ["GET /", "GET /login", "POST /login", "GET /setup", "GET /agent", "GET /docs", "POST /_blazor/negotiate", "GET /_framework/blazor.web.js.map", "POST /api/v1/admin/run", "GET /signin-oidc", "GET /nothing-here", "GET /viewer", "GET /network-access/sender"]),
        (AccessArea.Card, ["GET /embed/asset", "GET /EMBED/Asset/?key=x"]),
        (AccessArea.Dashboards, ["GET /view", "GET /View/?key=x"]),
        (AccessArea.Reporting, ["GET /odata/v1/", "GET /odata/v1/$metadata"]),
        (AccessArea.Assistants, ["POST /mcp"]),
        (AccessArea.Agents, ["POST /api/v1/agent/enroll", "POST /api/v1/agent/checkin", "GET /api/v1/agent/extensions/x", "POST /api/v1/ingest/device"]),
        (AccessArea.Monitoring, ["GET /health/live", "GET /health/ready", "GET /api/v1/health"]),
    ];

    [Fact]
    public async Task Every_part_is_open_to_its_addresses_and_closed_to_the_others()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await StartAsync(p);
        using var browser = host.Browser();
        string Of(AccessArea a) => $"10.0.{(int)a + 1}.5";

        // Off by default.
        foreach (var request in Parts.SelectMany(x => x.Requests)) Assert.False(await RefusedAsync(browser, request, "203.0.113.7"), request);

        await host.SetAsync(new NetworkAccessConfig { Enabled = true, Rules = Parts.ToDictionary(x => x.Area, x => new AccessRule { Mode = AccessMode.Listed, Addresses = [$"10.0.{(int)x.Area + 1}.0/24"] }) });
        foreach (var (area, requests) in Parts)
            foreach (var request in requests)
                foreach (var from in Enum.GetValues<AccessArea>())
                    Assert.Equal((request, from, from != area), (request, from, await RefusedAsync(browser, request, Of(from))));

        // A script for the agents: also for the admin who downloads it from the page.
        Assert.False(await RefusedAsync(browser, "GET /agent/windows", Of(AccessArea.Agents)));
        Assert.False(await RefusedAsync(browser, "GET /agent/unix", Of(AccessArea.Web)));
        Assert.True(await RefusedAsync(browser, "GET /agent/unix", Of(AccessArea.Card)));
        // The card and the dashboards need their style sheets.
        foreach (var from in new[] { AccessArea.Web, AccessArea.Card, AccessArea.Dashboards }) Assert.False(await RefusedAsync(browser, "GET /dashboard.css", Of(from)));
        Assert.True(await RefusedAsync(browser, "GET /dashboard.css", Of(AccessArea.Agents)));
        // An IPv4 client on a socket for both, and plain HTTP: refused before the redirect.
        Assert.False(await RefusedAsync(browser, "GET /login", "::ffff:10.0.1.5"));
        using var plain = host.Browser("http");
        Assert.True(await RefusedAsync(plain, "GET /login", "203.0.113.7"));

        // Paths an HTTP client would tidy up first belong to nothing, so to the web interface.
        foreach (var path in new[] { "//view", "/x/../view", "/view//", "/view\\", "/health/live/../../login" })
        {
            var ctx = await host.Server.SendAsync(c =>
            {
                (c.Request.Method, c.Request.Scheme, c.Request.Host, c.Request.Path) = ("GET", "https", new HostString("localhost"), path);
                c.Request.Headers[AddressHeader] = Of(AccessArea.Agents);
            });
            Assert.Equal((path, 403), (path, ctx.Response.StatusCode));
        }

        // The page shows who was refused, and how often.
        var entry = Assert.Single(host.Access.Refused, r => r.Sender.Address == "203.0.113.7");
        Assert.Equal((AccessArea.Web, 1, SenderKind.Client), (entry.Area, entry.Times, entry.Sender.Kind));
    }

    [Fact]
    public async Task Behind_a_proxy_the_address_of_the_client_counts_when_the_proxy_is_trusted()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await StartAsync(p);
        using var browser = host.Browser();
        // The range contains the proxy as well.
        await host.SetAsync(new NetworkAccessConfig { Enabled = true, Rules = { [AccessArea.Web] = new AccessRule { Mode = AccessMode.Listed, Addresses = ["10.0.0.0/8"] } } });
        const string proxy = "10.0.50.2";
        Task<bool> Via(params (string, string)[] headers) => RefusedAsync(browser, "GET /login", proxy, headers);

        // Not trusted: its own address would let everybody in who comes through it.
        Assert.True(await Via(("X-Forwarded-For", "203.0.113.7")));
        Assert.True(await Via(("X-Forwarded-For", "10.0.10.5")));
        Assert.True(await Via(("X-Forwarded-For", "203.0.113.7"), ("X-Original-For", "10.0.50.2")));
        Assert.True(await Via(("X-Real-IP", "203.0.113.7")));
        Assert.True(await Via(("X-Forwarded-Proto", "https")));
        Assert.True(await Via(("X-Forwarded-Host", "topfeed.example.ch")));
        Assert.True(await Via(("Via", "1.1 proxy")));
        Assert.Contains(host.Access.Refused, r => r.Sender == new Sender(proxy, SenderKind.UntrustedProxy));

        await host.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.ReverseProxy, new ReverseProxyConfig { Enabled = true, Trusted = [proxy] }, "test");
        await host.Services.GetRequiredService<ReverseProxyTrust>().ReloadAsync();
        Assert.False(await Via(("X-Forwarded-For", "10.0.10.5"), ("X-Forwarded-Proto", "https")));
        Assert.True(await Via(("X-Forwarded-For", "203.0.113.7"), ("X-Forwarded-Proto", "https")));
        // The client wrote an address of its own; the proxy added the real one at the end.
        Assert.True(await Via(("X-Forwarded-For", "10.0.10.5, 203.0.113.7")));
        // A proxy that does not say who its client is, or only in a way TopFeed does not read.
        Assert.True(await Via());
        Assert.True(await Via(("X-Forwarded-Proto", "https")));
        Assert.True(await Via(("X-Real-IP", "10.0.10.5")));
        Assert.Contains(host.Access.Refused, r => r.Sender == new Sender(proxy, SenderKind.SilentProxy));
        // Past the proxy: the headers of somebody else count for nothing.
        Assert.True(await RefusedAsync(browser, "GET /login", "203.0.113.7", ("X-Forwarded-For", "10.0.10.5")));
        Assert.False(await RefusedAsync(browser, "GET /login", "10.0.10.5"));
    }

    [Fact]
    public async Task A_client_in_the_network_of_a_trusted_proxy_is_a_client_when_the_proxy_names_it()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var trust = new ReverseProxyTrust(p.Configuration, settings, NullLoggerFactory.Instance);
        await settings.SetAsync(SettingKeys.ReverseProxy, new ReverseProxyConfig { Enabled = true, Trusted = ["192.168.1.0/24", "10.0.50.2", "10.0.50.3"] }, "test");
        await trust.ReloadAsync();
        Sender Seen(string from, params (string Name, string Value)[] headers)
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
            foreach (var (name, value) in headers) ctx.Request.Headers[name] = value;
            trust.Apply(ctx);
            return NetworkAccess.SenderOf(ctx);
        }
        Assert.Equal(new("192.168.1.50", SenderKind.Client), Seen("192.168.1.2", ("X-Forwarded-For", "192.168.1.50"), ("Via", "1.1 proxy"), ("X-Real-IP", "192.168.1.50")));
        // Without a name it may be the proxy or a client next to it.
        Assert.Equal(new("192.168.1.50", SenderKind.SilentProxy), Seen("192.168.1.50"));
        // Two proxies in a row: the last one names the first and not the client.
        Assert.Equal(new("10.0.50.2", SenderKind.SilentProxy), Seen("10.0.50.3", ("X-Forwarded-For", "10.0.50.2")));
        Assert.Equal(new("10.0.50.2", SenderKind.SilentProxy), Seen("10.0.50.3", ("X-Forwarded-For", "10.0.10.5, 10.0.50.2")));
        Assert.Equal(new("10.0.60.9", SenderKind.UntrustedProxy), Seen("10.0.50.3", ("X-Forwarded-For", "10.0.10.5, 10.0.60.9")));
        Assert.Equal(new("10.0.10.5", SenderKind.Client), Seen("10.0.50.3", ("X-Forwarded-For", "10.0.10.5")));
        Assert.Equal(new("10.0.10.5", SenderKind.Client), Seen("10.0.10.5"));
    }

    private sealed class Lines : ILogger<NetworkAccess>
    {
        public readonly List<string> Written = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Many_refused_addresses_fill_neither_the_log_nor_the_list()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.NetworkAccess, new NetworkAccessConfig { Enabled = true, Rules = { [AccessArea.Web] = new AccessRule { Mode = AccessMode.Listed, Addresses = ["10.0.10.5"] } } }, "test");
        var log = new Lines();
        var access = new NetworkAccess(settings, p.Configuration, log);
        await access.ReloadAsync();
        for (var round = 0; round < 3; round++)
            for (var n = 0; n < 500; n++)
            {
                var ctx = new DefaultHttpContext();
                ctx.Connection.RemoteIpAddress = IPAddress.Parse($"10.1.{n / 250}.{n % 250 + 1}");
                await access.HandleAsync(ctx, _ => throw new InvalidOperationException("let in"));
                Assert.Equal(403, ctx.Response.StatusCode);
            }
        Assert.Equal(100, access.Refused.Count);
        Assert.Equal(101, log.Written.Count);
        Assert.Contains("no more until the hour is over", log.Written[^1]);
    }

    [Fact]
    public async Task Whatever_opens_without_signing_in_says_which_part_it_belongs_to()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var host = await StartAsync(p);
        string[] signIn = ["/setup", "/login", "/logout", "/signed-out", "/sign-in-failed", "/access-denied", "/error"];
        var open = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null && e.Metadata.GetMetadata<AccessAreas>() is null)
            .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/')).Distinct().ToList();
        Assert.Empty(open.Except(signIn));
    }

    [Fact]
    public async Task Rules_that_cannot_be_read_open_nothing_and_the_configuration_switches_them_off()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        NetworkAccess Create(params (string, string?)[] values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Item1, v => v.Item2)).Build();
            return new NetworkAccess(settings, configuration, NullLogger<NetworkAccess>.Instance);
        }
        await settings.SetAsync(SettingKeys.NetworkAccess, new NetworkAccessConfig { Enabled = true, Rules = { [AccessArea.Web] = new AccessRule { Mode = AccessMode.Listed, Addresses = ["10.0.10.5"] } } }, "test");
        var access = Create();
        await access.ReloadAsync();
        Assert.True(access.Active);

        await p.QueryAsync(db => db.Settings.Where(s => s.Key == SettingKeys.NetworkAccess).ExecuteUpdateAsync(s => s.SetProperty(x => x.ValueJson, "{\"enabled\":\"?\"}")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.ReloadAsync());
        Assert.True(access.Active);

        // The application itself does not start either, and says what helps.
        await using (var host = await StartAsync(p))
        {
            var stopped = Assert.ThrowsAny<Exception>(() => host.Services);
            Assert.Contains("NetworkAccess__Enabled=false", stopped.ToString());
        }

        var off = Create((NetworkAccess.Switch, "false"));
        await off.ReloadAsync();
        Assert.False(off.Active);
        Assert.False(off.AllowedByConfiguration);
    }

    private sealed class Connection : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource _gone = new();
        public CancellationToken RequestAborted { get => _gone.Token; set { } }
        public void Abort() => _gone.Cancel();
    }

    [Fact]
    public async Task A_page_that_is_open_ends_when_its_address_is_no_longer_allowed()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var access = new NetworkAccess(settings, p.Configuration, NullLogger<NetworkAccess>.Instance);
        await access.ReloadAsync();
        (Task Ends, Connection Connection) Open(string from)
        {
            var connection = new Connection();
            var ctx = new DefaultHttpContext();
            ctx.Features.Set<IHttpRequestLifetimeFeature>(connection);
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
            ctx.Request.Path = "/_blazor";
            return (access.HandleAsync(ctx, c => Task.Delay(Timeout.Infinite, c.RequestAborted)), connection);
        }
        var stays = Open("10.0.10.5");
        var goes = Open("10.0.20.5");
        await settings.SetAsync(SettingKeys.NetworkAccess, new NetworkAccessConfig { Enabled = true, Rules = { [AccessArea.Web] = new AccessRule { Mode = AccessMode.Listed, Addresses = ["10.0.10.0/24"] } } }, "test");
        await access.ReloadAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => goes.Ends.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(stays.Ends.IsCompleted);
        stays.Connection.Abort();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stays.Ends);
    }
}
