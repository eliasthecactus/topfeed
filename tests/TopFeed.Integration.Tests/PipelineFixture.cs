using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TopFeed.Integration.Tests;

/// <summary>
/// One throwaway PostgreSQL database and one in-memory TOPdesk per test, with all seven demo integrations on fake data.
/// Needs a PostgreSQL server: TOPFEED_TEST_PG (admin connection string) or the dev container on localhost:5433.
/// </summary>
public sealed class Pipeline : IAsyncDisposable
{
    private const string DefaultAdmin = "Host=localhost;Port=5433;Database=postgres;Username=topfeed;Password=topfeed-dev";

    private readonly string _adminCs;
    private readonly string _dbName;
    public IConfiguration Configuration { get; } = new ConfigurationBuilder().AddInMemoryCollection().Build();
    public ServiceProvider Services { get; }
    public FakeTopdeskClient Topdesk { get; } = new(TopFeed.Infrastructure.Fake.FakeFleet.Default);
    public RecordingEmailSender Email { get; } = new();
    /// <summary>Set to make the orchestrator use another TOPdesk client (e.g. one that fails).</summary>
    public ITopdeskClient? TopdeskOverride { get; set; }
    /// <summary>Integrations whose pull returns a complete but empty result.</summary>
    public HashSet<string> EmptySources { get; } = [];

    private Pipeline(string adminCs, string dbName, string cs)
    {
        _adminCs = adminCs;
        _dbName = dbName;
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton(Configuration);
        services.AddTopFeedInfrastructure(cs);
        services.AddSingleton<ITopdeskClientFactory>(new FixedTopdeskFactory(this));
        services.AddSingleton<TopFeed.Infrastructure.Sources.SourceAdapterFactory>();
        services.AddSingleton<ISourceAdapterFactory>(sp => new EmptyingAdapterFactory(this, sp.GetRequiredService<TopFeed.Infrastructure.Sources.SourceAdapterFactory>()));
        services.AddSingleton<IEmailSender>(Email);
        Services = services.BuildServiceProvider();
    }

    public static async Task<Pipeline> CreateAsync(bool live = false)
    {
        var admin = Environment.GetEnvironmentVariable("TOPFEED_TEST_PG") ?? DefaultAdmin;
        var db = "topfeed_it_" + Guid.NewGuid().ToString("N")[..12];
        await using (var conn = new NpgsqlConnection(admin))
        {
            try { await conn.OpenAsync(); }
            catch (Exception ex) { throw new InvalidOperationException($"Integration tests need PostgreSQL (set TOPFEED_TEST_PG): {ex.Message}", ex); }
            await using var cmd = new NpgsqlCommand($"create database {db}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        var cs = new NpgsqlConnectionStringBuilder(admin) { Database = db, Pooling = false }.ConnectionString;
        var p = new Pipeline(admin, db, cs);
        await using (var ctx = await p.DbFactory.CreateDbContextAsync()) await ctx.Database.MigrateAsync();
        await p.SeedAsync(live);
        return p;
    }

    public IDbContextFactory<TopFeedDbContext> DbFactory => Services.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
    public SyncOrchestrator Orchestrator => Services.GetRequiredService<SyncOrchestrator>();
    public MatchResolutionService Resolution => Services.GetRequiredService<MatchResolutionService>();

    public async Task<RunResult> RunAsync()
    {
        var r = await Orchestrator.RunAsync("manual");
        Assert.Equal("ok", r.Status);
        return r;
    }

    public async Task<T> QueryAsync<T>(Func<TopFeedDbContext, Task<T>> query)
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        return await query(db);
    }

    private async Task SeedAsync(bool live)
    {
        var settings = Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = !live }, "test");
        await settings.SetAsync(SettingKeys.Notifications, new NotificationConfig
        {
            RecipientGroups = new()
            {
                ["support"] = ["support@example.ch"], ["asset_manager"] = ["assets@example.ch"],
                ["security"] = ["security@example.ch"], ["admins"] = ["it-admins@example.ch"],
            },
            SmtpHost = "smtp.example.ch",
        }, "test");
        var store = Services.GetRequiredService<IntegrationStore>();
        (string Id, IntegrationType Type)[] all =
        [
            ("topdesk", IntegrationType.Topdesk), ("push-agent", IntegrationType.PushAgent), ("ad", IntegrationType.ActiveDirectory),
            ("intune", IntegrationType.Intune), ("crowdstrike", IntegrationType.CrowdStrike), ("splashtop", IntegrationType.Splashtop),
            ("vcenter-1", IntegrationType.VCenter), ("azure", IntegrationType.Azure),
        ];
        foreach (var (id, type) in all)
            await store.SaveAsync(new IntegrationEntity { Id = id, Type = type.ToString(), Name = id, Enabled = true, DryRun = !live, UseFake = true, IntervalMinutes = 60 },
                new Dictionary<string, string>(), "test");
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await using var conn = new NpgsqlConnection(_adminCs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"drop database if exists {_dbName} with (force)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class EmptyingAdapterFactory(Pipeline pipeline, ISourceAdapterFactory inner) : ISourceAdapterFactory
    {
        public ISourceAdapter Get(IntegrationConfig config) =>
            pipeline.EmptySources.Contains(config.Id) ? new EmptyAdapter(inner.Get(config)) : inner.Get(config);
        public IReadOnlyList<SettingDescriptor> SettingsFor(IntegrationType type) => inner.SettingsFor(type);
    }

    private sealed class EmptyAdapter(ISourceAdapter inner) : ISourceAdapter
    {
        public IntegrationType Type => inner.Type;
        public IReadOnlyList<SettingDescriptor> Settings => inner.Settings;
        public Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct) => Task.FromResult(SourceFetchResult.Complete([]));
        public Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct) => inner.TestAsync(config, ct);
    }

    private sealed class FixedTopdeskFactory(Pipeline pipeline) : ITopdeskClientFactory
    {
        public ITopdeskClient Create(IntegrationConfig config) => pipeline.TopdeskOverride ?? pipeline.Topdesk;
    }
}

public sealed class RecordingEmailSender : IEmailSender
{
    private readonly List<NotificationMessage> _sent = [];
    public IReadOnlyList<NotificationMessage> Sent { get { lock (_sent) return _sent.ToList(); } }

    /// <summary>Set to make every send fail, like an SMTP server that is down.</summary>
    public bool Fail { get; set; }

    public Task SendAsync(NotificationMessage message, SmtpSettings smtp, CancellationToken ct)
    {
        if (Fail) throw new InvalidOperationException("SMTP server not reachable (test)");
        lock (_sent) _sent.Add(message);
        return Task.CompletedTask;
    }
}

/// <summary>The orchestrator allows one run per process, so pipeline tests must not run in parallel.</summary>
[CollectionDefinition("pipeline", DisableParallelization = true)]
public sealed class PipelineCollection;
