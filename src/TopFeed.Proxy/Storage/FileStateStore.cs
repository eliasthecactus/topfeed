using System.Text.Json;
using System.Text.RegularExpressions;

namespace TopFeed.Proxy.Storage;

/// <summary>An entry of the audit log with its time.</summary>
public sealed record AuditLine(DateTimeOffset At, AuditNote Note);

/// <summary>
/// The settings of the proxy in the data folder: one file for each value, and an audit log. A file is replaced as a whole, so a
/// power cut leaves the old one or the new one. Secrets are encrypted before they get here.
/// </summary>
public sealed partial class FileStateStore : IStateStore, IDisposable
{
    private const long MaxAuditBytes = 2 * 1024 * 1024;
    private readonly string folder;
    private readonly FileStream owner;
    private readonly SemaphoreSlim gate = new(1, 1);

    private sealed record Stored(string Value, DateTimeOffset UpdatedAt, string? UpdatedBy);

    /// <exception cref="InvalidOperationException">The folder cannot be written, or another proxy uses it.</exception>
    public FileStateStore(string folder)
    {
        this.folder = folder;
        try
        {
            CreateFolder(folder);
            // Two proxies with the same data would be the same proxy for TopFeed, and overwrite each other's settings.
            owner = new FileStream(Path.Combine(folder, "in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The data folder {folder} cannot be used: it must be writable for the user of the proxy, and only one proxy can use it at a time ({ex.Message}).", ex);
        }
    }

    public static void CreateFolder(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string PathOf(string key) => KeyPattern().IsMatch(key) ? Path.Combine(folder, key + ".json") : throw new ArgumentException("Unexpected name of a value.", nameof(key));

    public string? Read(string key)
    {
        try { return Json.Read<Stored>(File.ReadAllText(PathOf(key))).Value; }
        catch (FileNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidOperationException($"{PathOf(key)} is damaged: {ex.Message}", ex); }
    }

    public Task<string?> ReadAsync(string key, CancellationToken ct = default) => Task.FromResult(Read(key));

    public async Task ChangeAsync(string key, Func<string?, StateChange?> change, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (change(Read(key)) is not { } next) return;
            // First the log: a change without its entry must not happen.
            foreach (var note in next.Notes) await AppendAsync(note);
            var path = PathOf(key);
            if (next.Value is null) File.Delete(path);
            else await ReplaceAsync(path, Json.Write(new Stored(next.Value, DateTimeOffset.UtcNow, next.By)));
        }
        finally { gate.Release(); }
    }

    private static async Task ReplaceAsync(string path, string text)
    {
        var next = path + ".new";
        await using (var file = Create(next, FileMode.Create))
        {
            await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }
        File.Move(next, path, overwrite: true);
    }

    private static FileStream Create(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private string AuditPath => Path.Combine(folder, "audit.jsonl");

    public async Task AuditAsync(AuditNote note, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try { await AppendAsync(note); }
        finally { gate.Release(); }
    }

    private async Task AppendAsync(AuditNote note)
    {
        if (new FileInfo(AuditPath) is { Exists: true, Length: > MaxAuditBytes }) File.Move(AuditPath, Path.Combine(folder, "audit.old.jsonl"), overwrite: true);
        await using var file = Create(AuditPath, FileMode.Append);
        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Json.Write(new AuditLine(DateTimeOffset.UtcNow, note)) + "\n"));
    }

    /// <summary>The latest entries of the audit log, the newest first.</summary>
    public async Task<IReadOnlyList<AuditLine>> AuditAsync(int count, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(AuditPath)) return [];
            return [.. (await File.ReadAllLinesAsync(AuditPath, ct)).Reverse().Select(Json.TryRead<AuditLine>).OfType<AuditLine>().Take(count)];
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        owner.Dispose();
        gate.Dispose();
    }

    [GeneratedRegex(@"^[a-z0-9_]{1,60}\z")]
    private static partial Regex KeyPattern();
}
