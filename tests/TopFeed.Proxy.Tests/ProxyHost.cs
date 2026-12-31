using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TopFeed.Core.Model;
using TopFeed.Proxy;
using TopFeed.Proxy.Link;
using TopFeed.Proxy.Reading;
using TopFeed.Sources;
using TopFeed.Sources.Security;

namespace TopFeed.Proxy.Tests;

/// <summary>The systems the proxy of a test reads: what they return is up to the test.</summary>
internal sealed class TestSources : ISourceAdapterFactory
{
    private int _reads;
    public ISourceAdapterFactory Real { get; set; } = null!;
    public Func<IntegrationConfig, CancellationToken, Task<SourceFetchResult>> Read { get; set; } = (_, _) => Task.FromResult(SourceFetchResult.Complete(Machines(1, 2)));
    public int Reads => _reads;

    public ISourceAdapter Get(IntegrationConfig config) => new Adapter(this, config.Type);
    public IReadOnlyList<SettingDescriptor> SettingsFor(IntegrationType type) => Real.SettingsFor(type);

    public static List<SourceRecord> Machines(params int[] numbers) => [.. numbers.Select(n => new SourceRecord
    {
        Source = SourceKind.VCenter, RecordId = $"vm-{n}", LastSeen = DateTimeOffset.UtcNow, Ids = new() { Hostname = $"ot-{n}", VCenterVmInstanceUuid = $"5000c500-0000-4000-8000-{n:D12}" },
        Fields = new Dictionary<string, FieldValue> { ["hostname"] = new($"ot-{n}") },
    })];

    private sealed class Adapter(TestSources sources, IntegrationType type) : ISourceAdapter
    {
        public IntegrationType Type => type;
        public IReadOnlyList<SettingDescriptor> Settings => sources.SettingsFor(type);
        public Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
        {
            Interlocked.Increment(ref sources._reads);
            return sources.Read(config, ct);
        }
        public Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct) => Task.FromResult(new ConnectionTestResult(true, "ok"));
    }
}

/// <summary>The whole proxy with its own data folder. It contacts TopFeed only when a test says so.</summary>
/// <param name="topfeed">Takes the place of the connection to TopFeed.</param>
internal sealed class ProxyHost(HttpMessageHandler topfeed, string? data = null, string environment = "Staging") : WebApplicationFactory<ProxyApp>
{
    public const string AddressHeader = "X-Test-Address";
    public string Data { get; } = data ?? Directory.CreateTempSubdirectory("topfeed-proxy-").FullName;
    /// <summary>The next proxy of the test goes on with the data.</summary>
    public bool KeepData { get; set; }
    public TestSources Sources { get; } = new();

    public ProxyConnection Connection => Services.GetRequiredService<ProxyConnection>();
    public ProxyIntegrations Integrations => Services.GetRequiredService<ProxyIntegrations>();
    public ProxyWorker Worker => Services.GetRequiredService<ProxyWorker>();

    private sealed class Connections(TrustedCaStore authorities, HttpMessageHandler topfeed) : TopFeedConnections(authorities)
    {
        public override HttpMessageHandler Create(string? httpProxy, string? trustedKey, Action<SeenCertificate>? seen = null) => topfeed;
    }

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
        builder.UseEnvironment(environment);
        builder.UseSetting("Data:Directory", Data);
        builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
        builder.ConfigureTestServices(s =>
        {
            s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory?.Method.ReturnType == typeof(ProxyWorker)));
            var real = s.Single(d => d.ServiceType == typeof(ISourceAdapterFactory)).ImplementationType!;
            s.AddSingleton<ISourceAdapterFactory>(sp =>
            {
                Sources.Real = (ISourceAdapterFactory)ActivatorUtilities.CreateInstance(sp, real);
                return Sources;
            });
            s.AddSingleton<TopFeedConnections>(sp => new Connections(sp.GetRequiredService<TrustedCaStore>(), topfeed));
            s.AddSingleton<IStartupFilter, AddressFilter>();
        });
    }

    public Task ConnectAsync(string name = "OT network") => Connection.SaveAsync("https://localhost", name, null, null, "admin");

    public Task AddAsync(string id = "vcenter", bool on = true, bool isNew = true, string name = "vCenter OT", int interval = 60) => Integrations.SaveAsync(
        new() { Id = id, Type = IntegrationType.VCenter, Name = name, Enabled = on, IntervalMinutes = interval, Settings = new() { ["url"] = "https://vcenter.ot.example.ch" } }, isNew, new Dictionary<string, string>(), "admin");

    /// <summary>One contact with TopFeed, and what it started.</summary>
    public async Task ContactAsync()
    {
        await Worker.ContactAsync();
        await Worker.WhenIdleAsync();
    }

    public HttpClient Browser() => CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (!KeepData) Directory.Delete(Data, recursive: true);
    }
}
