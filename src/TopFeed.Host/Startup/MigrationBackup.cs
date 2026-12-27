using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace TopFeed.Host.Startup;

/// <summary>
/// A dump of the database right before a new version changes its tables. Migrations are not reversed, so going back to
/// the previous version needs one. The dump has the format and the name pattern of the backup scripts, so
/// restore.sh and topfeed-restore take it. The key ring is not part of it: an upgrade does not touch it.
/// </summary>
public static class MigrationBackup
{
    /// <summary>Dumps of this kind that are kept: the newest ones.</summary>
    public const int Keep = 3;
    private const string Suffix = "-before-upgrade.dump";

    /// <summary>
    /// With <c>Backup:Directory</c> set a failure throws, and the start ends with an unchanged database: who set a folder
    /// relies on the dump. Without a folder there is only a warning, so an installation that never had one still starts.
    /// </summary>
    /// <returns>The file written, or null when none was asked for.</returns>
    public static async Task<string?> RunAsync(string connectionString, int pending, IConfiguration config, ILogger log, CancellationToken ct = default)
    {
        if (!config.GetValue("Backup:BeforeMigration", true)) return null;
        var directory = config["Backup:Directory"]?.Trim();
        if (string.IsNullOrEmpty(directory))
        {
            log.LogWarning("This version changes the database ({Pending} migration(s)), and no backup is made first because Backup__Directory is not set. "
                + "Going back to the previous version needs a backup.", pending);
            return null;
        }

        var name = $"topfeed-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}{Suffix}";
        var file = Path.Combine(directory, name);
        // Same pattern as the scripts: an interrupted dump never leaves a file that looks complete.
        var partial = Path.Combine(directory, $".{name}.partial");
        log.LogInformation("This version changes the database ({Pending} migration(s)). Writing a backup to {File} first", pending, file);
        try
        {
            Directory.CreateDirectory(directory);
            CreatePrivate(partial);
            var environment = ConnectionEnvironment(connectionString);
            var dump = config["Backup:PgDump"] is { Length: > 0 } path ? path : "pg_dump";
            await RunToolAsync(dump, ["--format=custom", "--compress=6", "--no-owner", "--no-password", $"--file={partial}"], environment, ct);
            if (new FileInfo(partial).Length == 0) throw new InvalidOperationException("pg_dump wrote an empty file.");
            File.Move(partial, file);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            TryDelete(partial);
            throw new InvalidOperationException($"The backup before the database upgrade failed, so the upgrade was not started and the database is unchanged: {ex.Message} "
                + "Solve that, or start once with Backup__BeforeMigration=false after making a backup yourself.", ex);
        }
        foreach (var old in Directory.GetFiles(directory, "topfeed-*" + Suffix).OrderDescending(StringComparer.Ordinal).Skip(Keep)) TryDelete(old);
        log.LogInformation("Backup written: {File} ({Size:0.0} MB)", file, new FileInfo(file).Length / 1048576.0);
        return file;
    }

    /// <summary>The connection for pg_dump as environment variables: arguments are visible to every process on the host.</summary>
    public static Dictionary<string, string> ConnectionEnvironment(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        var env = new Dictionary<string, string> { ["PGPORT"] = b.Port.ToString(CultureInfo.InvariantCulture) };
        void Set(string key, string? value) { if (!string.IsNullOrEmpty(value)) env[key] = value; }
        Set("PGHOST", b.Host);
        Set("PGDATABASE", b.Database);
        Set("PGUSER", b.Username);
        Set("PGPASSWORD", b.Password);
        Set("PGPASSFILE", b.Passfile);
        Set("PGSSLCERT", b.SslCertificate);
        Set("PGSSLKEY", b.SslKey);
        env["PGSSLMODE"] = b.SslMode switch
        {
            SslMode.Disable => "disable", SslMode.Allow => "allow", SslMode.Require => "require",
            SslMode.VerifyCA => "verify-ca", SslMode.VerifyFull => "verify-full", _ => "prefer",
        };
        // Without a certificate file Npgsql checks against the system's authorities; libpq has to be told.
        Set("PGSSLROOTCERT", !string.IsNullOrEmpty(b.RootCertificate) ? b.RootCertificate : b.SslMode switch
        {
            SslMode.VerifyFull => "system", SslMode.VerifyCA => "/etc/ssl/certs/ca-certificates.crt", _ => null,
        });
        return env;
    }

    private static async Task RunToolAsync(string tool, string[] arguments, Dictionary<string, string> environment, CancellationToken ct)
    {
        var start = new ProcessStartInfo(tool, arguments) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var (key, value) in environment) start.Environment[key] = value;
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start."); }
        catch (Win32Exception ex) { throw new InvalidOperationException($"{tool} could not be started ({ex.Message}).", ex); }
        using (process)
        {
            var error = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(tool)} ended with exit code {process.ExitCode}: {error.Trim()}");
        }
    }

    /// <summary>An empty file only this user can read: the dump holds the whole inventory and the (encrypted) secrets.</summary>
    private static void CreatePrivate(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var _ = new FileStream(path, options);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
