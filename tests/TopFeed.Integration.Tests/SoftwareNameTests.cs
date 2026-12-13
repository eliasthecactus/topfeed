using Microsoft.EntityFrameworkCore;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class SoftwareNameTests
{
    [Theory]
    [InlineData("Microsoft Visual Studio Tools for Applications 2019", "16.0.31110", 50, "Microsoft Visual Studio Tools for… 16.0.31110")]
    [InlineData("7-Zip", "24.08", 50, "7-Zip 24.08")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64)", "14.38.33135", 40, "Microsoft Visual C++… 14.38.33135")]
    [InlineData("Tool", "1.0.0.0-beta.2026.12.13+build.abcdef", 20, "Tool 1.0.0.0-beta.2…")]
    public void A_name_is_shortened_in_the_product_and_keeps_its_version(string product, string version, int max, string expected)
    {
        var name = SoftwarePublisher.FitName(product, version, max);
        Assert.Equal(expected, name);
        Assert.True(name.Length <= max);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Software_assets_get_names_TOPdesk_takes(bool topdeskSaysTheLength)
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.NameMaxLength = 30;
        p.Topdesk.NoFieldLengths = !topdeskSaysTheLength;
        await p.Orchestrator.RunAsync("manual");

        var actions = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskSoftwareAssetCreate").ToListAsync());
        Assert.NotEmpty(actions);
        Assert.True(actions.All(a => a.Status != "Failed"), string.Join(" | ", actions.Where(a => a.Status == "Failed").Select(a => a.Summary + ": " + a.Error)));
        var names = p.Topdesk.Writes.Where(w => w.Kind == "create" && w.Payload.GetValueOrDefault("@template") == FakeTopdeskClient.SoftwareTemplateId)
            .Select(w => w.Payload["@name"]!).ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.True(n.Length <= 30, n));
        Assert.Contains(names, n => n.Contains('…'));
        Assert.Equal(names.Count, names.Distinct().Count());
    }
}

[Collection("pipeline")]
public sealed class SoftwareAssetDeletedTests
{
    [Fact]
    public async Task A_software_asset_deleted_in_TOPdesk_is_created_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.Orchestrator.RunAsync("manual");
        var version = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null && v.InstallCount > 0).OrderBy(v => v.Id).FirstAsync());
        Assert.True(p.Topdesk.RemoveAsset(version.TopdeskAssetId!));

        await p.Orchestrator.RunAsync("manual");
        var again = await p.QueryAsync(db => db.SoftwareVersions.FirstAsync(v => v.Id == version.Id));
        Assert.NotNull(again.TopdeskAssetId);
        Assert.NotEqual(version.TopdeskAssetId, again.TopdeskAssetId);
        Assert.NotNull(await p.Topdesk.GetAssetAsync(again.TopdeskAssetId!, CancellationToken.None));
        Assert.Contains(await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskSoftwareAssetCreate").Select(a => a.Reason).ToListAsync()),
            r => r != null && r.EndsWith("the asset was deleted in TOPdesk", StringComparison.Ordinal));

        // The others keep their assets: nothing else is created.
        var creates = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSoftwareAssetCreate"));
        await p.Orchestrator.RunAsync("manual");
        Assert.Equal(creates, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSoftwareAssetCreate")));
    }
}
