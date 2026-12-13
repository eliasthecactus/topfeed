using System.Globalization;
using ClosedXML.Excel;
using TopFeed.Host.Components.Shared;

namespace TopFeed.Host.Explore;

/// <summary>The result of the Explore page as CSV or as an Excel workbook, written to a temporary file that deletes itself when closed.</summary>
public static class ExploreExport
{
    public static Task<CsvExport.Result> CsvAsync(IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string>> rows) =>
        CsvExport.WriteAsync(rows.ToAsyncEnumerable(), string.Join(',', header.Select(Fmt.Csv)), r => r);

    /// <param name="numeric">Per column: written as a number when the value is one.</param>
    /// <param name="about">Lines for the second sheet: what was asked and when.</param>
    public static CsvExport.Result Excel(IReadOnlyList<string> header, IReadOnlyList<bool> numeric, IEnumerable<IReadOnlyList<string>> rows,
        IReadOnlyList<(string, string)> about)
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Result");
        for (var c = 0; c < header.Count; c++) sheet.Cell(1, c + 1).Value = header[c];
        sheet.Row(1).Style.Font.Bold = true;
        var count = 0;
        var capped = false;
        foreach (var row in rows)
        {
            if (count == CsvExport.MaxRows) { capped = true; break; }
            for (var c = 0; c < row.Count && c < header.Count; c++)
            {
                var cell = sheet.Cell(count + 2, c + 1);
                var v = row[c];
                if (numeric.ElementAtOrDefault(c) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) cell.Value = n;
                // As text: an Asset-ID like 0042 or a version like 1.10 stays as it is.
                else cell.Value = v;
            }
            count++;
        }
        if (count > 0)
        {
            sheet.Range(1, 1, count + 1, header.Count).SetAutoFilter();
            sheet.SheetView.FreezeRows(1);
        }
        sheet.Columns(1, header.Count).AdjustToContents(1, Math.Min(count + 1, 500), 8, 60);

        var info = book.Worksheets.Add("About");
        for (var i = 0; i < about.Count; i++)
        {
            info.Cell(i + 1, 1).Value = about[i].Item1;
            info.Cell(i + 1, 2).Value = about[i].Item2;
        }
        info.Column(1).Style.Font.Bold = true;
        info.Columns(1, 2).AdjustToContents(8, 100);

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 64 * 1024,
            Options = FileOptions.DeleteOnClose,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "topfeed-export-" + Path.GetRandomFileName()), options);
        try
        {
            book.SaveAs(file);
            file.Position = 0;
            return new CsvExport.Result(file, count, capped);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
