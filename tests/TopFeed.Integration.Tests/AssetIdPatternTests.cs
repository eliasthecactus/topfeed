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
        ["hostname"] = "pc-0042", ["serial_number"] = "5CG1234", ["model"] = "EliteBook 840", ["manufacturer"] = "",
    };

    [Theory]
    [InlineData("PC-{serial}", "PC-5CG1234")]
    [InlineData("PC-{Serial_Number}", "PC-5CG1234")]
    [InlineData("{HOSTNAME}", "pc-0042")]
    [InlineData("{model}  {serial}", "EliteBook 840 5CG1234")]
    [InlineData("{manufacturer}-{serial}", null)]   // a value is missing: the default name
    [InlineData("{cpu}", null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void A_pattern_fills_in_the_values_or_gives_way_to_the_default(string pattern, string? expected) =>
        Assert.Equal(expected, AssetIdPattern.Expand(pattern, k => Values.GetValueOrDefault(k)));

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
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().FirstAsync(c => !c.Resolved && c.Serial != null));

        var (name, template, fields) = await p.Resolution.ProposeAssetAsync(cluster.Id);
        Assert.NotNull(template);
        Assert.StartsWith("HW-", name);
        Assert.Equal(cluster.Serial!.ToUpperInvariant(), name[3..].ToUpperInvariant());

        // Created with that name even when the template numbers its assets.
        var tdTemplate = (await p.Topdesk.GetTemplatesAsync(CancellationToken.None))
            .First(t => t.Id == template.Reference || string.Equals(t.Name, template.Reference, StringComparison.OrdinalIgnoreCase));
        p.Topdesk.NumberedTemplates.Add(tdTemplate.Id);
        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template.Key, name, fields, "test");
        Assert.True(result.Ok, result.Message);
        Assert.Contains(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload.GetValueOrDefault("@name") == name);
    }
}
