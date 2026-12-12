using System.Text;

namespace TopFeed.Host.Components.Shared;

/// <summary>
/// Writes a CSV export to a temporary file instead of one string in memory. The page hands the stream to the
/// browser, which receives it in small pieces: a large export neither fills the server's memory nor blocks the
/// connection of the page with one huge message.
/// </summary>
public static class CsvExport
{
    /// <summary>Most rows one export contains.</summary>
    public const int MaxRows = 50_000;

    /// <param name="Content">The file, positioned at its start. It deletes itself when closed.</param>
    /// <param name="Rows">Rows written (without the header).</param>
    /// <param name="Capped">True when there were more rows than the limit.</param>
    public sealed record Result(Stream Content, int Rows, bool Capped);

    /// <summary>
    /// Writes the header and at most <paramref name="maxRows"/> rows. Every value is escaped with <see cref="Fmt.Csv"/>.
    /// Pass a query limited to <paramref name="maxRows"/> + 1 rows so that <see cref="Result.Capped"/> can be told.
    /// </summary>
    public static async Task<Result> WriteAsync<T>(IAsyncEnumerable<T> rows, string header, Func<T, IEnumerable<string?>> values,
        int maxRows = MaxRows, CancellationToken ct = default)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 64 * 1024,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        // Readable by the service account only: the export can hold the whole inventory.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "topfeed-export-" + Path.GetRandomFileName()), options);
        try
        {
            var count = 0;
            var capped = false;
            await using (var writer = new StreamWriter(file, new UTF8Encoding(false), 64 * 1024, leaveOpen: true))
            {
                writer.NewLine = "\n";
                await writer.WriteLineAsync(header.AsMemory(), ct);
                var line = new StringBuilder();
                await foreach (var row in rows.WithCancellation(ct))
                {
                    if (count == maxRows) { capped = true; break; }
                    line.Clear().AppendJoin(',', values(row).Select(Fmt.Csv));
                    await writer.WriteLineAsync(line, ct);
                    count++;
                }
            }
            file.Position = 0;
            return new Result(file, count, capped);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }
}
