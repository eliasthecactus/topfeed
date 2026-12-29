using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Host.Explore;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

public sealed class ExploreEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static ExploreDevice Device(string name, string template, string? os, params (string Product, string Version)[] installs) => new()
    {
        Id = Guid.NewGuid(), AssetId = name, Name = name, Template = template, Status = "Operational", Archived = name.StartsWith("OLD"),
        Fields = new(StringComparer.OrdinalIgnoreCase) { ["os"] = os, ["ram"] = name == "PC-1" ? "8192" : "16384" },
        LastSeen = name == "PC-3" ? Now.AddDays(-45) : Now.AddDays(-1), Activity = name switch { "PC-3" => "inactive", "SRV-1" => "orphan", _ => "active" },
        Installs = installs.Select(i => new ExploreInstall(i.Product, i.Version, "Vendor", "Intune", Now)).ToList(),
    };

    private static ExploreSnapshot Data()
    {
        var fields = ExploreFields.BuiltIn.Concat([
            new ExploreField("td.os", "Operating system", ExploreScope.Device, ExploreKind.Text, "TOPdesk fields"),
            new ExploreField("td.ram", "RAM (MB)", ExploreScope.Device, ExploreKind.Number, "TOPdesk fields"),
        ]).ToList();
        return new ExploreSnapshot
        {
            LoadedAt = Now, Fields = fields,
            Devices =
            [
                Device("PC-1", "Computer", "Windows 11", ("7-Zip", "24.8"), ("Google Chrome", "131.0")),
                Device("PC-2", "Computer", "Windows 11", ("7-Zip", "24.10"), ("7-Zip", "19.0")),
                Device("PC-3", "Computer", "Windows 10", ("Google Chrome", "120.0")),
                Device("PC-10", "Computer", null),
                Device("SRV-1", "Server", "Windows Server 2022", ("Microsoft SQL Server 2022", "16.0"), ("Microsoft Visual C++ 2015", "14.0")),
                Device("OLD-1", "Computer", "Windows 7", ("7-Zip", "9.20")),
            ],
        };
    }

    private static ExploreFilter F(string field, ExploreOp op, params string[] values) => new(field, op, [.. values]);
    private static ExploreQuery Q(params ExploreFilter[] filters) => ExploreQuery.Default with { Filters = [.. ExploreQuery.Default.Filters, .. filters] };
    private static List<string> Names(ExploreResult r) => r.Rows.Select(x => x.Cells[0]).ToList();

    [Fact]
    public void Archived_assets_are_left_out_by_default_and_names_sort_with_numbers_as_numbers()
    {
        var r = ExploreEngine.Run(Data(), Q(), Now);
        Assert.Equal(["PC-1", "PC-2", "PC-3", "PC-10", "SRV-1"], Names(r));
        Assert.Equal(5, r.Devices);
    }

    [Fact]
    public void Several_values_of_one_filter_are_alternatives_and_filters_combine()
    {
        Assert.Equal(["PC-3", "SRV-1"], Names(ExploreEngine.Run(Data(), Q(F("td.os", ExploreOp.Is, "Windows 10", "windows server 2022")), Now)));
        Assert.Equal(["PC-3"], Names(ExploreEngine.Run(Data(), Q(F("td.os", ExploreOp.Is, "Windows 10", "Windows Server 2022"), F(ExploreFields.Template, ExploreOp.Is, "Computer")), Now)));
        Assert.Equal(["PC-10"], Names(ExploreEngine.Run(Data(), Q(F("td.os", ExploreOp.Empty)), Now)));
        Assert.Equal(["PC-1", "PC-2", "PC-3"], Names(ExploreEngine.Run(Data(), Q(F("td.os", ExploreOp.StartsWith, "Windows 1")), Now)));
        Assert.Equal(["PC-1"], Names(ExploreEngine.Run(Data(), Q(F("td.ram", ExploreOp.Less, "10000")), Now)));
    }

    [Fact]
    public void Software_filters_hold_for_one_installation_together()
    {
        // 7-Zip below 24.9: PC-2 has 19.0 (and 24.10, which is above: versions compare as numbers), PC-1 has 24.8.
        var q = Q(F(ExploreFields.Product, ExploreOp.Is, "7-zip"), F(ExploreFields.Version, ExploreOp.Less, "24.9"));
        var r = ExploreEngine.Run(Data(), q, Now);
        Assert.Equal(["PC-1", "PC-2"], Names(r));
        Assert.Equal("19.0", r.Rows[1].Cells[r.Columns.ToList().FindIndex(c => c.Key == ExploreFields.Version)]);

        // A version below 20 of any product and a product 7-Zip: the same installation must be both.
        var mixed = ExploreEngine.Run(Data(), Q(F(ExploreFields.Product, ExploreOp.Is, "Google Chrome"), F(ExploreFields.Version, ExploreOp.Less, "20")), Now);
        Assert.Empty(mixed.Rows);
    }

    /// <summary>Views saved before 0.16 and links in e-mails hold the stored word.</summary>
    [Fact]
    public void Activity_is_shown_in_the_words_of_the_devices_page_and_filters_with_the_old_words_still_work()
    {
        Assert.Equal(["Active", "Inactive", "No source"], ExploreEngine.Suggestions(Data(), Q(), ExploreFields.Activity, null, Now).Select(s => s.Value));
        List<string> Found(string activity) => Names(ExploreEngine.Run(Data(), Q(F(ExploreFields.Activity, ExploreOp.Is, activity)), Now));
        foreach (var word in new[] { "active", "Active" }) Assert.Equal(["PC-1", "PC-2", "PC-10"], Found(word));
        foreach (var word in new[] { "inactive", "Inactive" }) Assert.Equal(["PC-3"], Found(word));
        foreach (var word in new[] { "orphan", "No source" }) Assert.Equal(["SRV-1"], Found(word));
    }

    [Fact]
    public void Installed_software_includes_and_excludes_with_wildcards()
    {
        Assert.Equal(["PC-3", "PC-10", "SRV-1"], Names(ExploreEngine.Run(Data(), Q(F(ExploreFields.InstalledSoftware, ExploreOp.Excludes, "7-Zip")), Now)));
        Assert.Equal(["SRV-1"], Names(ExploreEngine.Run(Data(), Q(F(ExploreFields.InstalledSoftware, ExploreOp.Includes, "Microsoft Visual C++*")), Now)));
        Assert.Equal(["PC-10"], Names(ExploreEngine.Run(Data(), Q(F(ExploreFields.InstalledSoftware, ExploreOp.Excludes)), Now)));
    }

    [Fact]
    public void Dates_older_than_a_number_of_days()
    {
        Assert.Equal(["PC-3"], Names(ExploreEngine.Run(Data(), Q(F(ExploreFields.LastSeen, ExploreOp.OlderThanDays, "30")), Now)));
        Assert.Equal(4, ExploreEngine.Run(Data(), Q(F(ExploreFields.LastSeen, ExploreOp.WithinDays, "30")), Now).Rows.Count);
        // A number no date can take is no filter, or as far as a date goes; it never fails the page.
        foreach (var odd in new[] { "NaN", "Infinity", "-Infinity" })
            Assert.Equal(5, ExploreEngine.Run(Data(), Q(F(ExploreFields.LastSeen, ExploreOp.OlderThanDays, odd)), Now).Rows.Count);
        Assert.Empty(ExploreEngine.Run(Data(), Q(F(ExploreFields.LastSeen, ExploreOp.OlderThanDays, "9999999")), Now).Rows);
        Assert.Equal(5, ExploreEngine.Run(Data(), Q(F(ExploreFields.LastSeen, ExploreOp.WithinDays, "1e300")), Now).Rows.Count);
    }

    [Fact]
    public void Dates_ahead_such_as_the_end_of_a_warranty()
    {
        var data = Data();
        var fields = data.Fields.Append(new("td.warranty", "Warranty", ExploreScope.Device, ExploreKind.Date, "TOPdesk fields")).ToList();
        var ends = new Dictionary<string, int?> { ["PC-1"] = 0, ["PC-2"] = 60, ["PC-3"] = 120, ["PC-10"] = -5, ["SRV-1"] = null };
        foreach (var d in data.Devices)
            if (ends.GetValueOrDefault(d.Name) is { } days) d.Fields["td.warranty"[3..]] = Now.AddDays(days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        data = new ExploreSnapshot { LoadedAt = Now, Fields = fields, Devices = data.Devices };
        List<string> Found(ExploreOp op, string value) => Names(ExploreEngine.Run(data, Q(F("td.warranty", op, value)), Now));
        Assert.Equal(["PC-1", "PC-2"], Found(ExploreOp.InNextDays, "90"));   // today counts, the past and an empty value do not
        Assert.Equal(["PC-1", "PC-10"], Found(ExploreOp.WithinDays, "30"));  // and a date ahead is not in the last days
        Assert.Equal(["PC-10", "SRV-1"], Found(ExploreOp.OlderThanDays, "1"));
    }

    [Fact]
    public void Software_and_installation_views_count_devices()
    {
        var software = ExploreEngine.Run(Data(), Q() with { View = ExploreView.Software, Sort = ExploreFields.Devices, Descending = true }, Now);
        Assert.Equal(7, software.Rows.Count);
        Assert.Equal(["Product", "Version", "Publisher", "Devices"], software.Columns.Select(c => c.Name));
        Assert.All(software.Rows, r => Assert.Equal("1", r.Cells[3]));

        var installs = ExploreEngine.Run(Data(), Q(F(ExploreFields.Product, ExploreOp.Is, "7-Zip")) with { View = ExploreView.Installations }, Now);
        Assert.Equal(3, installs.Rows.Count);
        Assert.Equal(2, installs.Devices);
    }

    [Fact]
    public void Groups_count_distinct_devices_and_a_crosstab_has_totals_per_first_field()
    {
        var q = Q(F(ExploreFields.Product, ExploreOp.Is, "7-Zip", "Google Chrome")) with { GroupBy = [ExploreFields.Product] };
        var r = ExploreEngine.Run(Data(), q, Now);
        Assert.Equal(["7-Zip:2", "Google Chrome:2"], r.Groups.Select(g => $"{g.Keys[0]}:{g.Devices}"));

        // Product and version pair up per installation: no "7-Zip 131.0" from PC-1's Chrome.
        var cross = ExploreEngine.Run(Data(), q with { GroupBy = [ExploreFields.Product, ExploreFields.Version] }, Now);
        Assert.Equal(["7-Zip 19.0", "7-Zip 24.8", "7-Zip 24.10", "Google Chrome 120.0", "Google Chrome 131.0"],
            cross.Groups.Select(g => $"{g.Keys[0]} {g.Keys[1]}").Order(Comparer<string>.Create(ExploreEngine.NaturalCompare)));
        // PC-2 has two 7-Zip versions: the bar of 7-Zip still counts it once.
        Assert.Equal(2, cross.Totals.Single(t => t.Keys[0] == "7-Zip").Devices);

        // A device field with a software field: each device with each of its matching products.
        var byTemplate = ExploreEngine.Run(Data(), q with { GroupBy = [ExploreFields.Template, ExploreFields.Product] }, Now);
        Assert.Equal(["Computer 7-Zip:2", "Computer Google Chrome:2"], byTemplate.Groups.Select(g => $"{g.Keys[0]} {g.Keys[1]}:{g.Devices}"));
    }

    [Fact]
    public void Suggestions_come_from_the_rows_that_pass_the_other_filters()
    {
        var q = Q(F(ExploreFields.Product, ExploreOp.Is, "7-Zip"));
        var versions = ExploreEngine.Suggestions(Data(), q, ExploreFields.Version, null, Now);
        Assert.Equal(["19.0", "24.8", "24.10"], versions.Select(v => v.Value).Order(Comparer<string>.Create(ExploreEngine.NaturalCompare)));
        // Changing the product filter itself: all products, not only 7-Zip.
        Assert.True(ExploreEngine.Suggestions(Data(), q, ExploreFields.Product, 1, Now).Count > 1);
    }

    [Fact]
    public void Search_and_unknown_fields()
    {
        var r = ExploreEngine.Run(Data(), Q(F("td.gone", ExploreOp.Is, "x")) with { Search = "srv" }, Now);
        Assert.Equal(["SRV-1"], Names(r));
        Assert.Single(r.Problems);
    }

    [Theory]
    [InlineData("9", "10", -1)]
    [InlineData("24.8", "24.10", -1)]
    [InlineData("NB-2", "NB-10", -1)]
    [InlineData("a", "A", 0)]
    [InlineData("1.0", "1.0.1", -1)]
    public void Natural_compare(string a, string b, int sign) => Assert.Equal(sign, Math.Sign(ExploreEngine.NaturalCompare(a, b)));

    [Fact]
    public void A_query_survives_the_link()
    {
        var q = Q(F(ExploreFields.Product, ExploreOp.Is, "Microsoft Visual C++*", "7-Zip")) with
        {
            View = ExploreView.Installations, GroupBy = [ExploreFields.Version], Display = "chart", Columns = ["td.os"], Search = "ä/ö+?",
        };
        var back = ExploreService.Decode(ExploreService.Encode(q));
        Assert.NotNull(back);
        Assert.Equal(Json.Write(q), Json.Write(back));
        Assert.DoesNotContain('+', ExploreService.Encode(q));
        Assert.Null(ExploreService.Decode("not base64!"));
    }

    [Fact]
    public void Excel_export_has_numbers_as_numbers_and_ids_as_text()
    {
        var result = ExploreExport.Excel(["Asset-ID", "Devices"], [false, true], [["0042", "7"], ["NB-1", "12"]], [("Show", "Devices")]);
        using var stream = result.Content;
        using var book = new XLWorkbook(stream);
        var sheet = book.Worksheet("Result");
        Assert.Equal("0042", sheet.Cell(2, 1).GetString());
        Assert.Equal(7d, sheet.Cell(2, 2).GetDouble());
        Assert.Equal(XLDataType.Number, sheet.Cell(3, 2).DataType);
        Assert.Equal("Devices", book.Worksheet("About").Cell(1, 2).GetString());
        Assert.Equal(2, result.Rows);
    }
}

[Collection("pipeline")]
public sealed class ExploreLoaderTests
{
    [Fact]
    public async Task The_snapshot_has_the_TOPdesk_assets_with_their_fields_and_software()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var templates = await p.Topdesk.GetTemplatesAsync(CancellationToken.None);
        var meta = templates.SelectMany(t => t.Fields).GroupBy(f => f.Id).ToDictionary(g => g.Key, g => (g.First().Name, g.First().Type));
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var data = await ExploreLoader.LoadAsync(db, mapping, meta, s => s, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(await db.Devices.CountAsync(d => d.TopdeskReadAt != null), data.Devices.Count);
        Assert.Equal(await db.DeviceSoftware.CountAsync(s => !db.SoftwareVersions.Any(v => v.Id == s.VersionId && db.SoftwareProducts.Any(x => x.Id == v.ProductId && x.Excluded))),
            data.Devices.Sum(d => d.Installs.Count));
        Assert.Contains(data.Fields, f => f.Key.StartsWith(ExploreFields.TopdeskPrefix) && f.Name == meta[f.Key[3..]].Name);
        Assert.All(data.Devices, d => Assert.False(string.IsNullOrEmpty(d.Template)));

        // A dropdown value is shown as its option's name, as in TOPdesk.
        var option = await db.TopdeskOptions.FirstOrDefaultAsync();
        if (option is not null)
            Assert.DoesNotContain(data.Devices, d => d.Fields.TryGetValue(option.FieldId, out var v) && v == option.OptionId && option.OptionId != option.Name);

        var r = ExploreEngine.Run(data, ExploreQuery.Default with { View = ExploreView.Software }, DateTimeOffset.UtcNow);
        Assert.NotEmpty(r.Rows);
    }

    /// <summary>Operating system, model and security are there without a TOPdesk field for them, in the words of the card.</summary>
    [Fact]
    public async Task Security_and_system_can_be_asked_for_without_a_TOPdesk_field()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        async Task<ExploreSnapshot> Load() => await p.QueryAsync(db => ExploreLoader.LoadAsync(db, mapping, new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, default));
        static Dictionary<string, int> Count(ExploreSnapshot data, string field) =>
            ExploreEngine.Run(data, ExploreQuery.Default with { GroupBy = [field], Display = "groups" }, DateTimeOffset.UtcNow).Groups.ToDictionary(g => g.Keys[0], g => g.Devices);

        var data = await Load();
        foreach (var key in new[] { ExploreFields.Os, ExploreFields.OsVersion, ExploreFields.Manufacturer, ExploreFields.Model, ExploreFields.Encryption, ExploreFields.EncryptionMethod,
                     ExploreFields.Tpm, ExploreFields.SecureBoot, ExploreFields.BiosPassword, ExploreFields.PowerOnPassword, ExploreFields.Compliance })
        {
            Assert.Contains(data.Fields, f => f.Key == key);
            Assert.Contains(data.Devices, d => ExploreEngine.DeviceValue(d, key) is { Length: > 0 });
        }
        Assert.Subset(new HashSet<string> { "Set", "Not set", ExploreEngine.EmptyValue }, Count(data, ExploreFields.BiosPassword).Keys.ToHashSet());
        Assert.Subset(new HashSet<string> { "2.0", "None", ExploreEngine.EmptyValue }, Count(data, ExploreFields.Tpm).Keys.ToHashSet());

        // One device after another state: only this one is found.
        var id = data.Devices.First(d => d.Facts.GetValueOrDefault(ExploreFields.EncryptionMethod) == "BitLocker, XTS-AES 256").Id;
        await p.QueryAsync(db => db.Database.ExecuteSqlAsync($$"""
            update devices set merged_json = jsonb_set(merged_json, '{bitlocker,value}', to_jsonb('{"os_volume":"off","method":"XtsAes256"}'::text)) where id = {{id}}
            """));
        await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"update source_records set normalized_json = normalized_json - 'drives' where device_id = {id}"));
        var suspended = ExploreEngine.Run(await Load(), ExploreQuery.Default with { Filters = [new ExploreFilter(ExploreFields.Encryption, ExploreOp.Is, ["Suspended or not finished"])] }, DateTimeOffset.UtcNow);
        Assert.Equal([id], suspended.Rows.Select(r => r.DeviceId!.Value));
    }
}
