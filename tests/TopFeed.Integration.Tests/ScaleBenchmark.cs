using System.Diagnostics;
using TopFeed.Core.Model;
using TopFeed.Infrastructure;
using TopFeed.Sources.Fake;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Search;
using TopFeed.Sources;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TopFeed.Integration.Tests;

/// <summary>Runs only when TOPFEED_SCALE_DEVICES is set, so the normal suite stays fast.</summary>
public sealed class ScaleFactAttribute : FactAttribute
{
    public ScaleFactAttribute([System.Runtime.CompilerServices.CallerFilePath] string? file = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = -1)
        : base(file, line)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TOPFEED_SCALE_DEVICES")))
            Skip = "Measurement, not a test: set TOPFEED_SCALE_DEVICES (for example 5000) to run it.";
    }
}

/// <summary>
/// Times sync runs over a synthetic fleet: the demo fleet scaled up, with a large software report per agent.
/// <code>TOPFEED_SCALE_DEVICES=5000 TOPFEED_SCALE_TITLES=150 dotnet test tests/TopFeed.Integration.Tests --filter FullyQualifiedName~ScaleBenchmark</code>
/// The figures are written to the test output and, when TOPFEED_SCALE_OUT names a file, appended to it.
/// </summary>
[Collection("pipeline")]
public sealed class ScaleBenchmark(ITestOutputHelper output)
{
    [ScaleFact]
    public async Task Sync_runs_over_a_large_fleet()
    {
        var clients = int.Parse(Environment.GetEnvironmentVariable("TOPFEED_SCALE_DEVICES")!);
        var titles = int.TryParse(Environment.GetEnvironmentVariable("TOPFEED_SCALE_TITLES"), out var t) ? t : 150;
        var admin = Environment.GetEnvironmentVariable("TOPFEED_TEST_PG") ?? "Host=localhost;Port=5433;Database=postgres;Username=topfeed;Password=topfeed-dev";
        var dbName = "topfeed_it_scale_" + Guid.NewGuid().ToString("N")[..8];
        await ExecuteAsync(admin, $"create database {dbName}");
        var lines = new List<string>();
        void Report(string line) { lines.Add(line); output.WriteLine(line); }
        try
        {
            var fleet = FakeFleet.Create(seed: 42, clients, DateTimeOffset.UtcNow);
            var topdesk = new FakeTopdeskClient(fleet);
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Error));
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            // The first live run of a new installation is held for review; here it is the run to be timed.
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Safety:Creates"] = "1000000000", ["Safety:SerialPercent"] = "100", ["Safety:RemovalPercent"] = "100",
            }).Build());
            services.AddTopFeedInfrastructure(new NpgsqlConnectionStringBuilder(admin) { Database = dbName, Pooling = false }.ConnectionString);
            services.AddSingleton<ITopdeskClientFactory>(new FixedTopdesk(topdesk));
            services.AddSingleton<ISourceAdapterFactory>(sp => new LargeReports(new SourceAdapterFactory(sp.GetServices<ISourceAdapter>()) { FakeFleet = fleet }, titles));
            services.AddSingleton<IEmailSender>(new RecordingEmailSender());
            await using var sp = services.BuildServiceProvider();
            var factory = sp.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
            await using (var db = await factory.CreateDbContextAsync()) await db.Database.MigrateAsync();
            var settings = sp.GetRequiredService<SettingsStore>();
            await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = true }, "test");
            var store = sp.GetRequiredService<IntegrationStore>();
            (string Id, IntegrationType Type)[] all =
            [
                ("topdesk", IntegrationType.Topdesk), ("push-agent", IntegrationType.PushAgent), ("ad", IntegrationType.ActiveDirectory),
                ("intune", IntegrationType.Intune), ("crowdstrike", IntegrationType.CrowdStrike), ("splashtop", IntegrationType.Splashtop),
                ("vcenter-1", IntegrationType.VCenter),
            ];
            foreach (var (id, type) in all)
                await store.SaveAsync(new IntegrationEntity
                    {
                        Id = id, Type = type.ToString(), Name = id, Enabled = true, DryRun = true, UseFake = true, IntervalMinutes = 60,
                        SettingsJson = type == IntegrationType.ActiveDirectory && Environment.GetEnvironmentVariable("TOPFEED_SCALE_DNS") != "0" ? """{"readDns":"true"}""" : "{}",
                    },
                    new Dictionary<string, string>(), "test");
            var orchestrator = sp.GetRequiredService<SyncOrchestrator>();

            async Task RunAsync(string what)
            {
                GC.Collect();
                // The working set is sampled: the peak the operating system reports is not available everywhere.
                long peak = 0;
                await using var sampler = new Timer(_ => peak = Math.Max(peak, Environment.WorkingSet), null, 0, 100);
                var timer = Stopwatch.StartNew();
                var run = await orchestrator.RunAsync("manual");
                timer.Stop();
                Report($"{what,-44} {timer.Elapsed.TotalSeconds,8:0.0} s   {run.Status,-8} peak working set {peak / (1024 * 1024),6} MB   TOPdesk writes {topdesk.Writes.Count}");
                if (run.Status == "failed") Report("  " + run.Summary.Replace("\n", "\n  "));
            }
            Task<int> CountAsync(string table) => QueryAsync(factory, $"select count(*)::int as \"Value\" from {table}");

            Report($"Fleet: {clients} clients, {titles} extra software titles per report.");
            await RunAsync("1. first run, dry run (all new)");
            Report($"   devices {await CountAsync("devices")}, source records {await CountAsync("source_records")}, installations {await CountAsync("device_software")}, " +
                   $"software versions {await CountAsync("software_versions")}, pending changes {await CountAsync("pending_changes")}");
            await RunAsync("2. quiet run, dry run");
            await using (var db = await factory.CreateDbContextAsync()) await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true));
            await RunAsync("3. every device merged again, dry run");
            await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "test");
            await using (var db = await factory.CreateDbContextAsync()) await db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, false));
            await RunAsync("4. first live run (preview, then all writes)");
            await RunAsync("5. quiet run, live");
            await using (var db = await factory.CreateDbContextAsync()) await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true));
            await RunAsync("6. every device merged again, live");
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("TOPFEED_SCALE_OUT") is { Length: > 0 } file) await File.AppendAllLinesAsync(file, lines.Append(""));
            await ExecuteAsync(admin, $"drop database if exists {dbName} with (force)");
        }
    }

    /// <summary>
    /// Times the search over the demo fleet, copied inside the database until it has the asked number of devices.
    /// <code>TOPFEED_SCALE_DEVICES=5000 dotnet test --project tests/TopFeed.Integration.Tests --filter-method "*Search_over_a_large_fleet"</code>
    /// </summary>
    [ScaleFact]
    public async Task Search_over_a_large_fleet()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var copies = int.Parse(Environment.GetEnvironmentVariable("TOPFEED_SCALE_DEVICES")!) / await db.Devices.CountAsync();
        await db.Database.ExecuteSqlAsync($"""
            insert into devices select (jsonb_populate_record(d, jsonb_build_object('id', md5(d.id::text || g)::uuid, 'topdesk_asset_id', d.topdesk_asset_id || '-' || g, 'topdesk_name', d.topdesk_name || '-' || g))).*
            from devices d cross join generate_series(1, {copies}) g
            """);
        await db.Database.ExecuteSqlAsync($"""
            insert into source_records select (jsonb_populate_record(r, jsonb_build_object('id', md5(r.id::text || g)::uuid, 'record_id', r.record_id || '-' || g, 'device_id', md5(r.device_id::text || g)::uuid))).*
            from source_records r cross join generate_series(1, {copies}) g where r.device_id is not null
            """);
        await db.Database.ExecuteSqlRawAsync("analyze");
        output.WriteLine($"{await db.Devices.CountAsync()} devices, {await db.SourceRecords.CountAsync()} source records");
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        foreach (var query in new[] { "nb", "nb-1013", "muster", "nosuchword", "10.1", "AA:BB:CC", "a1b2c3", "chrome 1" })
        {
            var words = SearchWord.Parse(query);
            var times = new List<double>();
            var (devices, machines, software) = (0, 0, 0);
            for (var i = 0; i < 6; i++)
            {
                var timer = Stopwatch.StartNew();
                devices = (await InventorySearch.DevicesAsync(db, words, mapping, 6)).Total;
                machines = (await InventorySearch.MachinesAsync(db, words, 6)).Total;
                software = (await InventorySearch.SoftwareAsync(db, words, 6)).Total;
                await InventorySearch.AlertsAsync(db, words, 6);
                times.Add(timer.Elapsed.TotalMilliseconds);
            }
            output.WriteLine($"{query,-12} median {times.Skip(1).Order().ElementAt(2),6:0} ms, slowest {times.Skip(1).Max(),6:0} ms   devices {devices}, machines {machines}, software {software}");
        }
    }

    private static async Task<int> QueryAsync(IDbContextFactory<TopFeedDbContext> factory, string sql)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Database.SqlQueryRaw<int>(sql).SingleAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class FixedTopdesk(ITopdeskClient client) : ITopdeskClientFactory
    {
        public ITopdeskClient Create(IntegrationConfig config) => client;
    }

    /// <summary>Gives every record that has a software report a large one: titles from a pool of 2000 products in a few versions.</summary>
    private sealed class LargeReports(ISourceAdapterFactory inner, int titles) : ISourceAdapterFactory
    {
        public ISourceAdapter Get(IntegrationConfig config) => new Adapter(inner.Get(config), titles);
        public IReadOnlyList<SettingDescriptor> SettingsFor(IntegrationType type) => inner.SettingsFor(type);

        private sealed class Adapter(ISourceAdapter inner, int titles) : ISourceAdapter
        {
            public IntegrationType Type => inner.Type;
            public IReadOnlyList<SettingDescriptor> Settings => inner.Settings;
            public Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct) => inner.TestAsync(config, ct);

            public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
            {
                var result = await inner.FetchAsync(config, ct);
                return result with { Records = result.Records.Select(Enlarge).ToList() };
            }

            private SourceRecord Enlarge(SourceRecord r)
            {
                if (r.Software is null) return r;
                var seed = r.RecordId.Aggregate(17, (h, c) => unchecked(h * 31 + c)) & int.MaxValue;
                var extra = Enumerable.Range(0, titles).Select(j => (seed + j * 37) % 2000).Distinct()
                    .Select(k => new SoftwareItem($"Scale App {k:0000}", $"{1 + k % 5}.{(seed + k) % 3}.0", $"Scale Vendor {k % 50}"));
                return r with { Software = r.Software with { Items = r.Software.Items.Concat(extra).ToList() } };
            }
        }
    }
}
