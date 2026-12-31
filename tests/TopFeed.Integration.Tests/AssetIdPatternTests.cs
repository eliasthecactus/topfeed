using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Classification;
using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class AssetIdPatternTests
{
    private static readonly Dictionary<string, string?> Values = new()
    {
        ["hostname"] = "pc-0042.kwo.local", ["serial_number"] = "5CG1234XYZ", ["model"] = "EliteBook 840 G9", ["manufacturer"] = "",
    };

    [Theory]
    [InlineData("PC-{serial}", "PC-5CG1234XYZ")]
    [InlineData("PC-{Serial_Number}", "PC-5CG1234XYZ")]
    [InlineData("{HOSTNAME}", "pc-0042.kwo.local")]
    [InlineData("{model}  {serial}", "EliteBook 840 G9 5CG1234XYZ")]
    [InlineData("{model[3]}", "Eli")]
    [InlineData("{serial[-4]}", "4XYZ")]
    [InlineData("{serial[2:4]}", "CG1")]
    [InlineData("{serial[8:]}", "XYZ")]
    [InlineData("{serial[40]}", "5CG1234XYZ")]
    [InlineData("{hostname|before:.|upper}", "PC-0042")]
    [InlineData("{hostname|after:.}", "kwo.local")]
    [InlineData("{model|word|lower}", "elitebook")]
    [InlineData("{model|nospace}", "EliteBook840G9")]
    [InlineData("{hostname|alnum}", "pc0042kwolocal")]
    [InlineData("{model|replace: :_}", "EliteBook_840_G9")]
    [InlineData("{model|replace:Elite}", "Book 840 G9")]
    [InlineData("{manufacturer|default:HP}-{serial[-3]}", "HP-XYZ")]
    [InlineData("{model[3]|upper}-{counter:5}", "ELI-00042")]
    [InlineData("{manufacturer}-{serial}", null)]   // a value is missing: the default name
    [InlineData("{cpu}", null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void A_pattern_fills_in_the_values_or_gives_way_to_the_default(string pattern, string? expected)
    {
        if (expected is not null) Assert.Null(AssetIdPattern.Validate(pattern, null, [.. Values.Keys]));
        Assert.Equal(expected, AssetIdPattern.Expand(pattern, k => Values.GetValueOrDefault(k), counter: 42));
    }

    [Theory]
    [InlineData("{serial", "A brace is not closed.")]
    [InlineData("PC-", "Use at least one value")]
    [InlineData("{cpu}", "Unknown value {cpu}")]
    [InlineData("{model|shout}", "unknown filter")]
    [InlineData("{model[0]}", "[0] gives nothing")]
    [InlineData("{model[5:2]}", "before its start")]
    [InlineData("{model:3}", "only {counter}")]
    [InlineData("{counter[2]}", "the counter takes no range")]
    [InlineData("{counter}-{counter}", "once")]
    [InlineData("{model|before}", "write before:X")]
    public void A_pattern_that_cannot_work_is_refused_with_the_reason(string pattern, string reason) =>
        Assert.Contains(reason, AssetIdPattern.Validate(pattern, null, [.. Values.Keys]));

    [Fact]
    public void A_name_too_long_is_cut_in_its_longest_value_and_keeps_the_counter()
    {
        var name = AssetIdPattern.Expand("SW-{product}-{counter:4}", k => k == "product" ? "Microsoft Visual Studio Tools for Applications" : null, 7, maxLength: 24);
        Assert.Equal("SW-Microsoft Visua…-0007", name);
    }

    [Fact]
    public async Task The_counter_continues_after_the_highest_Asset_ID_in_TOPdesk_and_skips_one_taken_meanwhile()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.RefuseDuplicateNames = true;
        p.Topdesk.OtherAssetNames.AddRange(["SW-00041", "SW-00007", "sw-00039", "SW-99x"]);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, (await settings.MappingAsync()) with { SoftwareAssetIdPattern = "SW-{counter:5}" }, "test");
        await p.Orchestrator.RunAsync("manual");

        var names = p.Topdesk.Writes.Where(w => w.Kind == "create" && w.Payload.GetValueOrDefault("@template") == FakeTopdeskClient.SoftwareTemplateId)
            .Select(w => w.Payload["@name"]!).ToList();
        Assert.NotEmpty(names);
        Assert.Equal(Enumerable.Range(42, names.Count).Select(n => $"SW-{n:00000}"), names);

        // A number is never given twice, even when its asset is gone: the highest given is kept.
        var counters = await p.QueryAsync(db => db.Settings.Where(s => s.Key == AssetIdNumbering.Setting).Select(s => s.ValueJson).SingleAsync());
        Assert.Contains($"{41 + names.Count}", counters);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var numbering = new AssetIdNumbering(db, p.Topdesk);
        foreach (var w in p.Topdesk.Writes.Where(w => w.Kind == "create").ToList()) p.Topdesk.RemoveAsset(w.Target);
        p.Topdesk.OtherAssetNames.Clear();
        Assert.Equal($"SW-{42 + names.Count:00000}", await numbering.PeekAsync("SW-{counter:5}", _ => null, null, CancellationToken.None));

        // An Asset-ID created in TOPdesk in the meantime: refused, and the next number is taken.
        p.Topdesk.OtherAssetNames.Add($"SW-{42 + names.Count:00000}");
        var fresh = new AssetIdNumbering(db, p.Topdesk);
        string? used = null;
        var id = await fresh.CreateAsync("SW-{counter:5}", _ => null, null, async n =>
        {
            used = n;
            if (n == $"SW-{42 + names.Count:00000}")
                throw new TopFeed.Infrastructure.Topdesk.TopdeskApiException(System.Net.HttpStatusCode.BadRequest, "POST", "/assets",
                    "{\"errors\":[{\"fieldName\":\"name\",\"message\":\"Wert muss eindeutig sein\"}]}");
            return await Task.FromResult("new-id");
        }, CancellationToken.None);
        Assert.Equal("new-id", id);
        Assert.Equal($"SW-{43 + names.Count:00000}", used);
    }

    [Fact]
    public async Task A_counter_counts_per_form_and_works_without_TOPdesk_search()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.NoNameSearch = true;
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var numbering = new AssetIdNumbering(db, p.Topdesk);
        Func<string, string?> hp = k => k == "manufacturer" ? "HP Inc." : null;
        Func<string, string?> dell = k => k == "manufacturer" ? "Dell" : null;
        const string pattern = "{manufacturer[2]|upper}-{counter:3}";
        Assert.Equal("HP-001", await numbering.CreateAsync(pattern, hp, null, n => Task.FromResult(n), CancellationToken.None));
        Assert.Equal("HP-002", await numbering.CreateAsync(pattern, hp, null, n => Task.FromResult(n), CancellationToken.None));
        Assert.Equal("DE-001", await numbering.CreateAsync(pattern, dell, null, n => Task.FromResult(n), CancellationToken.None));
        Assert.Null(await numbering.CreateAsync(pattern, _ => null, null, n => Task.FromResult(n), CancellationToken.None));
    }

    [Fact]
    public async Task Software_assets_take_the_pattern_also_when_TOPdesk_numbers_the_template()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.NumberedTemplates.Add(FakeTopdeskClient.SoftwareTemplateId);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, (await settings.MappingAsync()) with { SoftwareAssetIdPattern = "SW-{product} {version}" }, "test");
        await p.Orchestrator.RunAsync("manual");

        var names = p.Topdesk.Writes.Where(w => w.Kind == "create" && w.Payload.GetValueOrDefault("@template") == FakeTopdeskClient.SoftwareTemplateId)
            .Select(w => w.Payload["@name"]!).ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.StartsWith("SW-", n));
    }

    [Fact]
    public async Task Without_a_pattern_a_numbered_template_names_the_software_asset()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.NumberedTemplates.Add(FakeTopdeskClient.SoftwareTemplateId);
        await p.Orchestrator.RunAsync("manual");
        var names = p.Topdesk.Writes.Where(w => w.Kind == "create" && w.Payload.GetValueOrDefault("@template") == FakeTopdeskClient.SoftwareTemplateId)
            .Select(w => w.Payload["@name"]!).ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.StartsWith("A-", n));
    }

    /// <summary>The Devices page asks for the proposal again when someone chooses another template there.</summary>
    [Fact]
    public async Task Another_template_proposes_the_name_of_its_own_pattern()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        var first = mapping.HardwareTemplates[0];
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates =
            [
                first with { Key = "nb", Name = "Notebook", AssetIdPattern = "LAP-{counter:4}" },
                first with { Key = "pc", Name = "Desktop", AssetIdPattern = "DESK-{counter:5}" },
                first with { Key = "plain", Name = "Without a pattern", AssetIdPattern = "" },
            ],
            TemplateRules = [], FallbackTemplate = "nb",
        }, "test");
        // Prefixes the demo assets do not have ("NB-1119").
        p.Topdesk.OtherAssetNames.AddRange(["LAP-0600", "DESK-00041"]);
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().OrderBy(c => c.Id).FirstAsync(c => !c.Resolved && c.Hostname != null));

        var proposed = await p.Resolution.ProposeAssetAsync(cluster.Id);
        Assert.Equal(("Notebook", "LAP-0601"), (proposed.Template?.Name, proposed.Name));
        var other = await p.Resolution.ProposeAssetAsync(cluster.Id, templateKey: "pc");
        Assert.Equal(("Desktop", "DESK-00042"), (other.Template?.Name, other.Name));
        var plain = await p.Resolution.ProposeAssetAsync(cluster.Id, templateKey: "plain");
        Assert.Equal(cluster.Hostname!.ToUpperInvariant(), plain.Name);
        // Looking at a template takes no number.
        Assert.Equal("LAP-0601", (await p.Resolution.ProposeAssetAsync(cluster.Id, templateKey: "nb")).Name);
    }

    [Fact]
    public async Task A_new_hardware_asset_is_proposed_and_created_with_the_template_pattern()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { AssetIdPattern = "HW-{serial}" }).ToList(),
        }, "test");
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().OrderBy(c => c.Id).FirstAsync(c => !c.Resolved && c.Serial != null));

        var (name, template, fields) = await p.Resolution.ProposeAssetAsync(cluster.Id);
        Assert.NotNull(template);
        Assert.StartsWith("HW-", name);
        var serialField = fields.Single(f => f.Key == "serial").Value;   // the merged value, as the sync writes it
        Assert.Equal("HW-" + serialField, name);

        // With a counter: proposed with the next free number, which is only taken when the asset is created.
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { AssetIdPattern = "HW-{counter:4}" }).ToList(),
        }, "test");
        p.Topdesk.OtherAssetNames.Add("HW-0099");
        Assert.Equal("HW-0100", (await p.Resolution.ProposeAssetAsync(cluster.Id)).Name);
        Assert.Equal("HW-0100", (await p.Resolution.ProposeAssetAsync(cluster.Id)).Name);
        p.Topdesk.OtherAssetNames.Add("HW-0100");   // taken in TOPdesk after the proposal
        p.Topdesk.RefuseDuplicateNames = true;
        var counted = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template.Key, "HW-0100", fields, "test");
        Assert.True(counted.Ok, counted.Message);
        Assert.Contains(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload.GetValueOrDefault("@name") == "HW-0101");
        p.Topdesk.RefuseDuplicateNames = false;
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { AssetIdPattern = "HW-{serial}" }).ToList(),
        }, "test");
        cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().OrderBy(c => c.Id).FirstAsync(c => !c.Resolved && c.Serial != null));
        (name, template, fields) = await p.Resolution.ProposeAssetAsync(cluster.Id);

        // Created with that name even when the template numbers its assets.
        Assert.NotNull(template);
        var tdTemplate = (await p.Topdesk.GetTemplatesAsync(CancellationToken.None))
            .First(t => t.Id == template.Reference || string.Equals(t.Name, template.Reference, StringComparison.OrdinalIgnoreCase));
        p.Topdesk.NumberedTemplates.Add(tdTemplate.Id);
        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template.Key, name, fields, "test");
        Assert.True(result.Ok, result.Message);
        Assert.Contains(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload.GetValueOrDefault("@name") == name);
    }
}
