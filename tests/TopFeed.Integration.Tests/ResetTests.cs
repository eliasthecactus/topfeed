using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>The Reset page: only the data, the data with chosen settings, or everything.</summary>
[Collection("pipeline")]
public sealed class ResetTests
{
    private static ResetService Resets(Pipeline p) => p.Services.GetRequiredService<ResetService>();
    private static SettingsStore Settings(Pipeline p) => p.Services.GetRequiredService<SettingsStore>();

    /// <summary>What an admin does after a reset: integrations on, dry run off.</summary>
    private static async Task SwitchOnAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        await db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, true));
        await Settings(p).SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "test");
    }

    private static async Task AddKeptThingsAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        db.ApiKeys.Add(new ApiKeyEntity { Id = Guid.CreateVersion7(), Name = "rollout", Scope = "ingest", Prefix = "aaaa", KeyHash = "x", CreatedAt = now });
        db.ApiKeys.Add(new ApiKeyEntity { Id = Guid.CreateVersion7(), Name = "monitor", Scope = "monitoring", Prefix = "bbbb", KeyHash = "y", CreatedAt = now });
        db.AgentEnrollments.Add(new AgentEnrollmentEntity
        {
            Id = Guid.CreateVersion7(), AgentId = "agent-1", SecretHash = "h1", Status = "approved", RequestedAt = now, LastReportAt = now,
            PreviewJson = Json.Write(new AgentPreview("existing", Guid.NewGuid(), "NB-1", "Serial", "Updates TOPdesk asset NB-1")),
        });
        db.SoftwareProducts.Add(new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|not tracked", DisplayName = "Not tracked", Excluded = true, CreatedAt = now });
        foreach (var key in new[] { ResetCatalog.LocalAdminKey, ResetCatalog.LocalViewersKey, CertificateAlerts.ServerCertificateKey, AgentSigning.SettingKey, SettingKeys.Agent, SettingKeys.Fields, AssetIdNumbering.Setting, "device_columns:someone", ClusterClaim.Key(Guid.NewGuid()) })
            db.Settings.Add(new SettingEntity { Key = key, ValueJson = "{}", UpdatedAt = now });
        await db.SaveChangesAsync();
        await Settings(p).SetAsync(SettingKeys.Rules, await Settings(p).RulesAsync() with { MacStabilityDays = 21, SoftwareArchiveReasonId = "reason-unused" }, "test");
        await Settings(p).SetAsync(SettingKeys.TopdeskMapping, await Settings(p).MappingAsync(), "test");
    }

    private static Task<List<string>> KeysAsync(Pipeline p) => p.QueryAsync(db => db.Settings.Select(s => s.Key).ToListAsync());

    [Fact]
    public async Task Every_table_belongs_to_a_group()
    {
        await using var p = await Pipeline.CreateAsync();
        var entities = await p.QueryAsync(db => Task.FromResult(db.Model.GetEntityTypes().Select(e => e.ClrType).ToList()));
        var missing = entities.Where(t => !ResetCatalog.Tables.ContainsKey(t) && !ResetCatalog.ByRow.ContainsKey(t)).Select(t => t.Name);
        Assert.True(!missing.Any(), "Add to ResetCatalog: " + string.Join(", ", missing));
        Assert.Empty(ResetCatalog.Tables.Keys.Intersect(ResetCatalog.ByRow.Keys));
    }

    [Fact]
    public void Every_setting_belongs_to_a_group()
    {
        // Constants that name a setting: all in SettingKeys, and elsewhere those called Setting, ...Key or ...KeyPrefix.
        string[] notSettings = ["drives:"];   // a label in a Splashtop note
        var keys = new[] { typeof(SettingsStore).Assembly, typeof(LocalAdminService).Assembly, typeof(TopFeed.Host.Security.NetworkAccess).Assembly, typeof(ISourceAdapter).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)
                        && (f.DeclaringType == typeof(SettingKeys) || Regex.IsMatch(f.Name, "(Setting|Key|KeyPrefix)$")))
            .Select(f => (f.DeclaringType!.Name, Value: (string)f.GetRawConstantValue()!))
            .Where(f => Regex.IsMatch(f.Value, "^[a-z]+(_[a-z]+)*:?$") && !notSettings.Contains(f.Value)).ToList();
        Assert.Contains(keys, k => k.Value == "local_admin");
        Assert.Contains(keys, k => k.Value == "topdesk_read_cursor");

        var missing = keys.Where(k => !ResetCatalog.Settings.ContainsKey(k.Value)).Select(k => $"{k.Name}: {k.Value}");
        Assert.True(!missing.Any(), "Add to ResetCatalog: " + string.Join(", ", missing));
    }

    [Fact]
    public async Task A_run_stores_no_setting_that_is_not_in_the_list()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        Assert.DoesNotContain(await KeysAsync(p), k => ResetCatalog.GroupOf(k) is null);
    }

    [Fact]
    public async Task Data_only_clears_what_was_collected_and_keeps_the_settings()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await AddKeptThingsAsync(p);
        var mapping = await p.QueryAsync(db => db.Settings.Where(s => s.Key == SettingKeys.TopdeskMapping).Select(s => s.ValueJson).SingleAsync());
        var secrets = await p.QueryAsync(db => db.Integrations.OrderBy(i => i.Id).Select(i => i.SecretsProtected).ToListAsync());
        var writes = p.Topdesk.Writes.Count;
        var raised = new List<string>();
        Settings(p).Changed += raised.Add;

        var counts = await Resets(p).ResetDataAsync([], "admin");

        Assert.True(counts is { Devices: > 100, Records: > 100, SoftwareVersions: > 0, Runs: 1 });
        Assert.Equal(writes, p.Topdesk.Writes.Count);   // nothing happens in TOPdesk
        Assert.Contains(SettingKeys.DryRun, raised);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        foreach (var type in ResetCatalog.Tables.Where(t => t.Value == ResetGroup.Data).Select(t => db.Model.FindEntityType(t.Key)!.GetTableName()!).Distinct())
            Assert.Equal((type, 0), (type, await RowsAsync(db, type)));
        Assert.Equal("Not tracked", (await db.SoftwareProducts.SingleAsync()).DisplayName);

        var keys = await KeysAsync(p);
        Assert.DoesNotContain(keys, k => ResetCatalog.GroupOf(k) == ResetGroup.Data);
        foreach (var kept in new[] { ResetCatalog.LocalAdminKey, ResetCatalog.LocalViewersKey, CertificateAlerts.ServerCertificateKey, AgentSigning.SettingKey, SettingKeys.Agent, SettingKeys.Fields, SettingKeys.Notifications, AssetIdNumbering.Setting, "device_columns:someone" })
            Assert.Contains(kept, keys);
        Assert.Equal(mapping, await db.Settings.Where(s => s.Key == SettingKeys.TopdeskMapping).Select(s => s.ValueJson).SingleAsync());
        var rules = await Settings(p).RulesAsync();
        Assert.Equal((21, "reason-unused"), (rules.MacStabilityDays, rules.SoftwareArchiveReasonId));

        var integrations = await db.Integrations.OrderBy(i => i.Id).ToListAsync();
        Assert.Equal(8, integrations.Count);
        Assert.Equal(secrets, integrations.Select(i => i.SecretsProtected));
        Assert.All(integrations, i => Assert.True(!i.Enabled && i.LastRunAt == null && i.LastRecordCount == null));
        Assert.True((await Settings(p).DryRunAsync()).Global);

        Assert.Equal(2, await db.ApiKeys.CountAsync());
        var agent = await db.AgentEnrollments.SingleAsync();
        Assert.Equal("approved", agent.Status);
        Assert.Null(agent.LastReportAt);   // the next check-in asks for a full report
        Assert.Null(Json.TryRead<AgentPreview>(agent.PreviewJson)!.DeviceId);
        var audit = await db.ConfigAudit.SingleAsync(a => a.Area == ResetService.AuditArea);
        Assert.Equal(("admin", "data"), (audit.User, audit.Key));
        Assert.True(await db.ConfigAudit.CountAsync() > 5);
        Assert.Equal("skipped", (await p.Orchestrator.RunAsync("scheduled")).Status);
    }

    [Fact]
    public async Task After_a_data_reset_nothing_is_created_twice_in_TOPdesk()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await p.RunAsync();
        var assets = p.Topdesk.AssetCount;
        var devices = await p.QueryAsync(db => db.Devices.CountAsync());
        var links = await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId != null));
        var software = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => v.TopdeskAssetId).OrderBy(x => x).ToListAsync());
        Assert.NotEmpty(software);

        await Resets(p).ResetDataAsync([], "admin");
        await SwitchOnAsync(p);
        await p.RunAsync();
        await p.RunAsync();

        Assert.Equal(assets, p.Topdesk.AssetCount);
        Assert.Equal(devices, await p.QueryAsync(db => db.Devices.CountAsync()));
        Assert.Equal(links, await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId != null)));
        Assert.Equal(software, await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => v.TopdeskAssetId).OrderBy(x => x).ToListAsync()));
        Assert.True(await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).AllAsync(v => v.Adopted)));
    }

    [Fact]
    public async Task The_chosen_groups_are_cleared_as_well()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await AddKeptThingsAsync(p);

        await Resets(p).ResetDataAsync([ResetGroup.Topdesk], "admin");
        var keys = await KeysAsync(p);
        Assert.DoesNotContain(SettingKeys.TopdeskMapping, keys);
        Assert.DoesNotContain(AssetIdNumbering.Setting, keys);
        Assert.False(await p.QueryAsync(db => db.Integrations.AnyAsync(i => i.Type == "Topdesk")));
        Assert.Equal(7, await p.QueryAsync(db => db.Integrations.CountAsync()));
        var rules = await Settings(p).RulesAsync();
        Assert.Equal((21, ""), (rules.MacStabilityDays, rules.SoftwareArchiveReasonId));   // an ID of the old TOPdesk

        await Resets(p).ResetDataAsync([ResetGroup.Sources], "admin");
        Assert.Equal(0, await p.QueryAsync(db => db.Integrations.CountAsync()));

        await Resets(p).ResetDataAsync([ResetGroup.Rules], "admin");
        Assert.Equal(new RulesConfig().MacStabilityDays, (await Settings(p).RulesAsync()).MacStabilityDays);
        Assert.Equal(0, await p.QueryAsync(db => db.SoftwareProducts.CountAsync()));
        Assert.Equal("smtp.example.ch", (await Settings(p).NotificationsAsync()).SmtpHost);

        await Resets(p).ResetDataAsync([ResetGroup.Notifications], "admin");
        Assert.DoesNotContain(SettingKeys.Notifications, await KeysAsync(p));
        Assert.Equal(1, await p.QueryAsync(db => db.AgentEnrollments.CountAsync()));

        await Resets(p).ResetDataAsync([ResetGroup.Agents], "admin");
        Assert.Equal(0, await p.QueryAsync(db => db.AgentEnrollments.CountAsync()));
        Assert.Equal("monitor", (await p.QueryAsync(db => db.ApiKeys.SingleAsync())).Name);
        Assert.Contains(AgentSigning.SettingKey, await KeysAsync(p));
    }

    [Fact]
    public async Task Moving_to_another_TOPdesk_links_the_devices_there()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var links = await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId != null));
        var other = new FakeTopdeskClient(TopFeed.Sources.Fake.FakeFleet.Default);
        var before = p.Topdesk.Writes.Count;

        await Resets(p).ResetDataAsync([ResetGroup.Topdesk], "admin");
        p.TopdeskOverride = other;
        await p.Services.GetRequiredService<IntegrationStore>().SaveAsync(
            new IntegrationEntity { Id = "topdesk-new", Type = nameof(IntegrationType.Topdesk), Name = "New", Enabled = true, UseFake = true, IntervalMinutes = 60 }, new Dictionary<string, string>(), "test");
        await SwitchOnAsync(p);
        await p.RunAsync();

        Assert.Equal(before, p.Topdesk.Writes.Count);
        Assert.Equal(links, await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId != null)));
        Assert.Contains(other.Writes, w => w.Kind == "create");   // software assets the new one does not have
    }

    [Fact]
    public async Task Everything_empties_the_database_and_starts_a_new_log()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await AddKeptThingsAsync(p);

        await Resets(p).ResetEverythingAsync("admin");

        await using var db = await p.DbFactory.CreateDbContextAsync();
        foreach (var table in db.Model.GetEntityTypes().Select(e => e.GetTableName()!).Distinct().Where(t => t != "config_audit"))
            Assert.Equal((table, 0), (table, await RowsAsync(db, table)));
        var entry = await db.ConfigAudit.SingleAsync();
        Assert.Equal(("admin", "everything", 1L), (entry.User, entry.Key, entry.Id));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());   // the schema is untouched
    }

    [Fact]
    public async Task A_reset_waits_for_a_running_sync_and_gives_up_without_changing_anything()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // Another instance holds the lock of the sync.
        await using var other = new NpgsqlConnection(await p.QueryAsync(db => Task.FromResult(db.Database.GetConnectionString())));
        await other.OpenAsync();
        await using (var take = new NpgsqlCommand("select pg_advisory_lock(@k)", other))
        {
            take.Parameters.AddWithValue("k", 0x54_4F_50_46_45_45_44L);
            await take.ExecuteNonQueryAsync();
        }
        Resets(p).Wait = TimeSpan.FromSeconds(1);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Resets(p).ResetDataAsync([], "admin"));
        Assert.Contains("still running", ex.Message);
        Assert.True(await p.QueryAsync(db => db.Devices.AnyAsync()));
        Assert.False(p.Orchestrator.IsRunning);

        Resets(p).Wait = TimeSpan.FromSeconds(30);
        var reset = Resets(p).ResetDataAsync([], "admin");
        await Task.Delay(500);
        Assert.False(reset.IsCompleted);
        Assert.Equal("skipped", (await p.Orchestrator.RunAsync("manual")).Status);   // no sync starts in between
        await other.CloseAsync();
        await reset;
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync()));
    }

    [Fact]
    public async Task A_reset_that_fails_changes_nothing()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // The last step of the reset, the audit entry, is refused.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("alter table config_audit add constraint no_reset check (area <> 'reset')");
        var devices = await p.QueryAsync(db => db.Devices.CountAsync());

        await Assert.ThrowsAnyAsync<Exception>(() => Resets(p).ResetDataAsync([ResetGroup.Topdesk, ResetGroup.Rules], "admin"));
        await Assert.ThrowsAnyAsync<Exception>(() => Resets(p).ResetEverythingAsync("admin"));

        Assert.Equal(devices, await p.QueryAsync(db => db.Devices.CountAsync()));
        Assert.Equal(8, await p.QueryAsync(db => db.Integrations.CountAsync(i => i.Enabled)));
        Assert.False((await Settings(p).DryRunAsync()).Global);
    }

    /// <summary>The table names come from the model, so there is nothing to escape.</summary>
    private static Task<int> RowsAsync(TopFeedDbContext db, string table)
    {
        var sql = "select count(*)::int as \"Value\" from \"" + table + "\"";
        return db.Database.SqlQueryRaw<int>(sql).SingleAsync();
    }
}
