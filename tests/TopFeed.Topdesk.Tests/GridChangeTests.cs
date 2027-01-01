using System.Text.Json;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Topdesk.Tests;

/// <summary>The before and after of a list written to TOPdesk.</summary>
public sealed class GridChangeTests
{
    private static readonly IReadOnlyList<string> ByProduct = ["product", "source"];

    private static IReadOnlyDictionary<string, string?> Row(string product, string version, string source = "CrowdStrike Falcon", string status = "Installed", string? lastSeen = null) =>
        new Dictionary<string, string?> { ["product"] = product, ["version"] = version, ["publisher"] = "X & Y", ["source"] = source, ["status"] = status, ["last_seen"] = lastSeen };

    private static (Dictionary<string, string?> Before, Dictionary<string, string?> After) Read((string Before, string After) text) =>
        (JsonSerializer.Deserialize<Dictionary<string, string?>>(text.Before)!, JsonSerializer.Deserialize<Dictionary<string, string?>>(text.After)!);

    [Fact]
    public void Only_the_rows_that_differ_are_kept_with_what_changed()
    {
        var text = new GridChange(
            [Row("7-Zip", "24.08", lastSeen: "2027-01-01"), Row("Firefox", "1"), Row("Gone", "3"), Row("Missing", "4")],
            [Row("7-Zip", "24.08", lastSeen: "2027-01-02"), Row("Firefox", "2"), Row("Missing", "4", status: "Not reported since 2027-01-01"), Row("New", "5")]).Text(ByProduct);

        var (before, after) = Read(text);
        Assert.Equal(new() { ["Firefox"] = "version: 1", ["Missing"] = "status: Installed", ["New"] = null, ["Gone"] = "version: 3, publisher: X & Y, source: CrowdStrike Falcon" }, before);
        Assert.Equal(new() { ["Firefox"] = "version: 2", ["Missing"] = "status: Not reported since 2027-01-01", ["New"] = "version: 5, publisher: X & Y, source: CrowdStrike Falcon", ["Gone"] = null }, after);
        Assert.Contains("X & Y", text.Before);   // kept as it reads
    }

    [Fact]
    public void A_product_that_moves_to_another_source_is_one_row()
    {
        var (before, after) = Read(new GridChange([Row("7-Zip", "24.08"), Row("Firefox", "1")], [Row("7-Zip", "24.08", "Push agent"), Row("Firefox", "2", "Push agent")]).Text(ByProduct));
        Assert.Equal(new() { ["7-Zip"] = "source: CrowdStrike Falcon", ["Firefox"] = "version: 1, source: CrowdStrike Falcon" }, before);
        Assert.Equal(new() { ["7-Zip"] = "source: Push agent", ["Firefox"] = "version: 2, source: Push agent" }, after);
    }

    [Fact]
    public void A_product_that_is_there_twice_is_named_with_its_source()
    {
        // The agent's row finds its own one from before, although the other one comes first and has the same name.
        var (before, after) = Read(new GridChange([Row("SDK", "8", "Push agent")], [Row("SDK", "9"), Row("SDK", "8.1", "Push agent"), Row("SDK", "7", "Push agent")]).Text(ByProduct));
        Assert.Equal(["SDK, CrowdStrike Falcon", "SDK, Push agent", "SDK, Push agent (2)"], before.Keys);
        Assert.Equal(before.Keys, after.Keys);
        Assert.Equal([null, "version: 8", null], before.Values);
        Assert.Equal("version: 8.1", after["SDK, Push agent"]);
    }

    [Fact]
    public void A_long_list_keeps_whole_rows_and_counts_the_others()
    {
        var rows = Enumerable.Range(1, 500).Select(i => Row($"Product {i:000}", "1.0")).ToList();
        var text = new GridChange([], rows).Text(ByProduct);
        Assert.InRange(text.After.Length, GridChange.MaxText / 2, GridChange.MaxText);
        var (before, after) = Read(text);
        Assert.Equal(before.Keys, after.Keys);
        Assert.Equal($"and {500 - (after.Count - 1)} more", after["…"]);

        // The list that is only planned, too.
        var planned = GridChange.Rows(rows);
        Assert.InRange(planned.Length, GridChange.MaxText / 2, GridChange.MaxText);
        using var doc = JsonDocument.Parse(planned);
        Assert.Equal($"and {500 - (doc.RootElement.GetArrayLength() - 1)} more", doc.RootElement[doc.RootElement.GetArrayLength() - 1].GetString());
        Assert.Equal("[]", GridChange.Rows(Array.Empty<string>()));
    }

    [Fact]
    public void A_list_written_again_with_the_same_rows_says_so()
    {
        var (before, after) = new GridChange([Row("A", "1"), Row("B", "1")], [Row("B", "1", lastSeen: "2027-01-02"), Row("A", "1")]).Text(ByProduct);
        Assert.Equal(("(no row differs)", "(no row differs)"), (before, after));
    }

    [Fact]
    public void A_list_without_its_key_columns_still_names_its_rows()
    {
        IReadOnlyDictionary<string, string?> Only(string version) => new Dictionary<string, string?> { ["version"] = version };
        var (before, after) = Read(new GridChange([Only("1")], [Only("2"), Only("")]).Text(ByProduct));
        Assert.Equal(["2", "(row without values)", "1"], before.Keys);
        Assert.Equal(("version: 1", null), (before["1"], after["1"]));
    }
}
