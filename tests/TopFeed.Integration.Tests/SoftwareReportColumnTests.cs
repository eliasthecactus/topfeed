using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TopFeed.Integration.Tests;

/// <summary>
/// The software report of a source record is stored in its own column (software_json), not inside the record's JSON:
/// only the software steps read it.
/// </summary>
[Collection("pipeline")]
public sealed class SoftwareReportColumnTests
{
    private sealed record Row(Guid Id, string Normalized, string? Software, string Hash);

    private static Task<List<Row>> RowsAsync(Pipeline p) => p.QueryAsync(db => db.Database
        .SqlQuery<Row>($"""select id as "Id", normalized_json::text as "Normalized", software_json::text as "Software", content_hash as "Hash" from source_records order by id""")
        .ToListAsync());

    private static Task<List<string>> InstallationsAsync(Pipeline p) => p.QueryAsync(db => db.Database
        .SqlQuery<string>($"""select device_id::text || '|' || version_id::text || '|' || source as "Value" from device_software order by 1""").ToListAsync());

    [Fact]
    public async Task The_report_is_stored_apart_from_the_record_and_read_only_on_request()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var rows = await RowsAsync(p);
        Assert.Contains(rows, r => r.Software is not null);
        Assert.All(rows, r => Assert.Null(Json.Read<SourceRecord>(r.Normalized).Software));
        Assert.All(rows.Where(r => r.Software is not null), r => Assert.NotNull(Json.Read<SoftwareReport>(r.Software!).Items));
        // The software steps found the reports: installations and the catalog are there.
        Assert.NotEmpty(await InstallationsAsync(p));

        await using var db = await p.DbFactory.CreateDbContextAsync();
        Assert.DoesNotContain("software_json", db.SourceRecords.ToQueryString());
        Assert.DoesNotContain("software_json", db.SourceRecords.Where(r => r.DeviceId != null).OrderBy(r => r.Id).ToQueryString());
        Assert.Contains("software_json", db.SourceRecordSoftware.ToQueryString());

        // With its report a record is the record the source sent: same hashes as stored.
        var withReport = rows.First(x => x.Software is not null).Id;
        var entity = await db.SourceRecords.AsNoTracking().FirstAsync(r => r.Id == withReport);
        var software = await SourceRecordJson.SoftwareOfAsync(db, [entity.Id], default);
        Assert.Equal(entity.ContentHash, RecordStore.Hashes(ValueRuleService.Original(entity, software[entity.Id])));
        Assert.NotEqual(entity.ContentHash, RecordStore.Hashes(ValueRuleService.Original(entity)));
    }

    [Fact]
    public async Task A_quiet_pull_changes_no_record_and_a_changed_report_is_stored()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var before = await RowsAsync(p);
        var run = await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.SyncRuns.Where(r => r.Id == run.RunId).Select(r => r.RecordsChanged).SingleAsync()));
        Assert.Equal(before.Select(r => (r.Id, r.Software, r.Hash)), (await RowsAsync(p)).Select(r => (r.Id, r.Software, r.Hash)));

        // The same record with another report, then with none.
        var linked = await p.QueryAsync(x => x.SourceRecords.Where(r => r.DeviceId != null).Select(r => r.Id).ToHashSetAsync());
        var stored = before.First(r => r.Software is not null && linked.Contains(r.Id));
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var entity = await db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == stored.Id);
        var record = SourceRecordJson.Read(entity.NormalizedJson, stored.Software);
        var changed = record with { Software = new SoftwareReport([new SoftwareItem("Scale Tool", "1.0", "Scale Vendor")], IsComplete: true) };
        await RecordStore.UpsertAsync(db, entity.IntegrationId, [changed], isFullSnapshot: false, isComplete: true, new MatchSettings(), DateTimeOffset.UtcNow, default);
        var after = (await RowsAsync(p)).Single(r => r.Id == stored.Id);
        Assert.Equal("Scale Tool", Assert.Single(Json.Read<SoftwareReport>(after.Software!).Items).Name);
        Assert.NotEqual(stored.Hash, after.Hash);
        Assert.Null(Json.Read<SourceRecord>(after.Normalized).Software);
        Assert.True(await p.QueryAsync(x => x.Devices.Where(d => d.Id == entity.DeviceId).Select(d => d.Dirty).SingleAsync()));

        await RecordStore.UpsertAsync(db, entity.IntegrationId, [record with { Software = null }], isFullSnapshot: false, isComplete: true, new MatchSettings(), DateTimeOffset.UtcNow, default);
        Assert.Null((await RowsAsync(p)).Single(r => r.Id == stored.Id).Software);
    }

    [Fact]
    public async Task Nul_characters_in_a_report_do_not_stop_the_source()
    {
        // PostgreSQL stores no NUL in jsonb; version resources of Windows files can end with some.
        await using var p = await Pipeline.CreateAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var record = new SourceRecord
        {
            Source = SourceKind.CrowdStrike, RecordId = "aid-nul",
            Software = new SoftwareReport([new SoftwareItem("Tool\0", "1.2.3\0\0", @"C:\u0000 Vendor")], IsComplete: true),
        };
        await RecordStore.UpsertAsync(db, "crowdstrike", [record], isFullSnapshot: false, isComplete: true, new MatchSettings(), DateTimeOffset.UtcNow, default);
        var item = Assert.Single(Json.Read<SoftwareReport>((await RowsAsync(p)).Single().Software!).Items);
        Assert.Equal(("Tool", "1.2.3", @"C:\u0000 Vendor"), (item.Name, item.Version, item.Publisher));
    }

    [Fact]
    public void A_failed_save_names_the_reason_of_the_database()
    {
        var pg = new Npgsql.PostgresException("unsupported Unicode escape sequence", "ERROR", "ERROR", "22P05");
        Assert.Equal("Saving to the database failed: unsupported Unicode escape sequence (22P05)", SyncOrchestrator.Reason(new DbUpdateException("See the inner exception for details.", pg)));
        Assert.Equal("HTTP 500", SyncOrchestrator.Reason(new InvalidOperationException("HTTP 500")));
    }

    [Fact]
    public async Task The_migration_moves_the_reports_of_stored_records_and_back()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var before = await RowsAsync(p);
        var installations = await InstallationsAsync(p);
        Assert.Contains(before, r => r.Software is not null);

        // Back to the schema before the column: the report is inside the record's JSON again, as older versions stored it.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var migrations = db.Database.GetMigrations().ToList();
            var own = migrations.Single(m => m.EndsWith("_SoftwareReportColumn", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[migrations.IndexOf(own) - 1]);
            var old = await db.Database.SqlQuery<string>($"""select normalized_json::text as "Value" from source_records order by id""").ToListAsync();
            Assert.Equal(before.Select(r => r.Software is not null), old.Select(json => Json.Read<SourceRecord>(json).Software is not null));
            Assert.Equal(0, await db.Database.SqlQuery<int>($"""select count(*)::int as "Value" from information_schema.columns where table_name = 'source_records' and column_name = 'software_json'""").SingleAsync());
            await db.Database.MigrateAsync();
        }

        // Forward again, with rows present: everything is where it was, hashes included.
        Assert.Equal(before, await RowsAsync(p));
        // The next run sees the records as unchanged and keeps every installation.
        var run = await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.SyncRuns.Where(r => r.Id == run.RunId).Select(r => r.RecordsChanged).SingleAsync()));
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.Equal(installations, await InstallationsAsync(p));
    }
}
