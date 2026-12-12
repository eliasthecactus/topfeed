using System.Text;
using TopFeed.Core.Transformation;
using TopFeed.Host.Components.Shared;

namespace TopFeed.Integration.Tests;

/// <summary>Helpers of the admin UI that do not need a browser.</summary>
public class UiHelperTests
{
    [Fact]
    public void Custom_fields_with_a_duplicate_key_do_not_fail_and_the_first_wins()
    {
        try
        {
            Display.SetCustomFields(
            [
                new CustomField { Key = "risk_score", Name = "Risk score" },
                new CustomField { Key = "risk_score", Name = "Second entry" },
                new CustomField { Key = "kernel", Name = "" },
                new CustomField { Key = " ", Name = "Blank key" },
            ]);

            Assert.Equal(["custom_kernel", "custom_risk_score"], Display.CustomFieldKeys);
            Assert.Equal("Risk score", Display.Field("custom_risk_score"));
            Assert.Equal("kernel", Display.Field("custom_kernel"));
        }
        finally
        {
            Display.SetCustomFields([]);
        }
    }

    [Fact]
    public async Task Csv_export_escapes_values_and_reports_the_row_count()
    {
        var result = await CsvExport.WriteAsync(Rows(3), "n,text", n => [n.ToString(), n == 2 ? "=1+1, \"x\"" : null]);
        await using var content = result.Content;

        Assert.Equal(3, result.Rows);
        Assert.False(result.Capped);
        using var reader = new StreamReader(content, Encoding.UTF8);
        Assert.Equal("n,text\n\"1\",\"\"\n\"2\",\"'=1+1, \"\"x\"\"\"\n\"3\",\"\"\n", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Csv_export_stops_at_the_limit_and_removes_its_file_when_closed()
    {
        var result = await CsvExport.WriteAsync(Rows(6), "n", n => [n.ToString()], maxRows: 5);
        var path = Assert.IsType<FileStream>(result.Content).Name;

        Assert.Equal(5, result.Rows);
        Assert.True(result.Capped);
        Assert.True(File.Exists(path));
        await result.Content.DisposeAsync();
        Assert.False(File.Exists(path));

        var exact = await CsvExport.WriteAsync(Rows(5), "n", n => [n.ToString()], maxRows: 5);
        await using var _ = exact.Content;
        Assert.Equal(5, exact.Rows);
        Assert.False(exact.Capped);
    }

    private static async IAsyncEnumerable<int> Rows(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }
}
