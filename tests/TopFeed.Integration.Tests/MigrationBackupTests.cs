using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Host.Startup;

namespace TopFeed.Integration.Tests;

/// <summary>
/// The dump before an upgrade, with a stand-in for pg_dump: the real one has to match the server's version, which a test
/// machine does not promise. The images are checked with the real one by the upgrade test of the release workflow.
/// </summary>
[Collection("pipeline")]
public sealed class MigrationBackupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("topfeed-backup-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Tool(string body)
    {
        var path = Path.Combine(_dir, "pg_dump.sh");
        File.WriteAllText(path, "#!/bin/sh\nfor a in \"$@\"; do case \"$a\" in --file=*) out=${a#--file=} ;; esac; done\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private IConfiguration Config(string? tool, params (string Key, string? Value)[] more) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Backup:Directory"] = Backups, ["Backup:PgDump"] = tool }
            .Concat(more.Select(m => KeyValuePair.Create(m.Key, m.Value))).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Last().Value)).Build();

    private string Backups => Path.Combine(_dir, "backups");
    private string[] Files => Directory.Exists(Backups) ? Directory.GetFiles(Backups).Select(f => Path.GetFileName(f)).Order().ToArray() : [];

    private static async Task<List<string>> DowngradeAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[^2]);
        return all;
    }

    private static Task<List<string>> PendingAsync(Pipeline p) => p.QueryAsync(async db => (await db.Database.GetPendingMigrationsAsync()).ToList());

    [Fact]
    public async Task An_upgrade_writes_a_dump_first()
    {
        await using var p = await Pipeline.CreateAsync();
        var all = await DowngradeAsync(p);
        Assert.Equal([all[^1]], await PendingAsync(p));

        var config = Config(Tool("echo \"$PGDATABASE $PGUSER $PGPASSWORD\" > \"$out\""));
        await DatabaseInitializer.InitializeAsync(p.Services, config, NullLogger.Instance);
        Assert.Empty(await PendingAsync(p));
        var file = Assert.Single(Files);
        Assert.Matches(@"^topfeed-\d{8}-\d{6}-before-upgrade\.dump$", file);
        var path = Path.Combine(Backups, file);
        Assert.StartsWith("topfeed_it_", await File.ReadAllTextAsync(path)); // the database of this test, by environment
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

        // Nothing to migrate: no further dump.
        await DatabaseInitializer.InitializeAsync(p.Services, config, NullLogger.Instance);
        Assert.Single(Files);
    }

    [Theory]
    [InlineData("echo 'server version mismatch' >&2; exit 1", "server version mismatch")]
    [InlineData("exit 0", "empty file")]
    [InlineData(null, "could not be started")]
    public async Task A_failed_dump_leaves_the_database_as_it_was(string? body, string reason)
    {
        await using var p = await Pipeline.CreateAsync();
        await DowngradeAsync(p);
        var config = Config(body is null ? Path.Combine(_dir, "missing") : Tool(body));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.InitializeAsync(p.Services, config, NullLogger.Instance));
        Assert.Contains(reason, ex.Message);
        Assert.Contains("Backup__BeforeMigration=false", ex.Message);
        Assert.Single(await PendingAsync(p));
        Assert.Empty(Files);
    }

    [Theory]
    [InlineData("Backup:Directory", "")]
    [InlineData("Backup:BeforeMigration", "false")]
    public async Task Without_a_folder_or_switched_off_the_upgrade_runs_without_a_dump(string key, string value)
    {
        await using var p = await Pipeline.CreateAsync();
        await DowngradeAsync(p);
        await DatabaseInitializer.InitializeAsync(p.Services, Config(Tool("exit 1"), (key, value)), NullLogger.Instance);
        Assert.Empty(await PendingAsync(p));
        Assert.Empty(Files);
    }

    [Fact]
    public async Task Only_the_newest_dumps_are_kept_and_other_files_stay()
    {
        Directory.CreateDirectory(Backups);
        foreach (var name in new[] { "topfeed-20260101-000000-before-upgrade.dump", "topfeed-20260201-000000-before-upgrade.dump",
                     "topfeed-20260301-000000-before-upgrade.dump", "topfeed-20260101-000000.dump" })
            await File.WriteAllTextAsync(Path.Combine(Backups, name), "x");
        await MigrationBackup.RunAsync("Host=db;Database=topfeed;Username=u", 1, Config(Tool("echo x > \"$out\"")), NullLogger.Instance);
        Assert.Equal(MigrationBackup.Keep + 1, Files.Length);
        Assert.Contains("topfeed-20260101-000000.dump", Files);
        Assert.DoesNotContain("topfeed-20260101-000000-before-upgrade.dump", Files);
    }

    [Fact]
    public void The_connection_is_handed_over_as_environment()
    {
        var env = MigrationBackup.ConnectionEnvironment("Host=/var/run/topfeed;Database=topfeed;Username=app");
        Assert.Equal(("/var/run/topfeed", "topfeed", "app", "5432", "prefer"), (env["PGHOST"], env["PGDATABASE"], env["PGUSER"], env["PGPORT"], env["PGSSLMODE"]));
        Assert.False(env.ContainsKey("PGPASSWORD"));
        env = MigrationBackup.ConnectionEnvironment("Host=db;Port=5433;Database=t;Username=u;Password=\"a;b\";SSL Mode=VerifyFull");
        Assert.Equal(("5433", "a;b", "verify-full", "system"), (env["PGPORT"], env["PGPASSWORD"], env["PGSSLMODE"], env["PGSSLROOTCERT"]));
        Assert.Equal("/ca.pem", MigrationBackup.ConnectionEnvironment("Host=db;SSL Mode=VerifyCA;Root Certificate=/ca.pem")["PGSSLROOTCERT"]);
    }
}
