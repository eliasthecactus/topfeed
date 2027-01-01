using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>A software asset TOPdesk already has is used instead of creating a second one.</summary>
[Collection("pipeline")]
public sealed class SoftwareAdoptionTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>The product and version of an asset the demo data leads to, so the tests can put one into TOPdesk first.</summary>
    private static async Task<(string Product, string Version, string? Publisher)> WantedAsync()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var v = await p.QueryAsync(db => db.SoftwareVersions.Where(v => db.PendingChanges.Any(c => c.Key == "sw-create:" + v.Id.ToString()))
            .Join(db.SoftwareProducts, v => v.ProductId, x => x.Id, (v, x) => new { x.DisplayName, v.Version, x.Publisher })
            .Where(x => x.Publisher != null).OrderBy(x => x.DisplayName).ThenBy(x => x.Version).FirstAsync());
        return (v.DisplayName, v.Version, v.Publisher);
    }

    private static Task<string> AddAsync(Pipeline p, string product, string version, string? publisher, bool? ticked = null)
    {
        var fields = new Dictionary<string, string?> { ["product"] = product, ["version"] = version, ["publisher"] = publisher };
        if (ticked is { } t) fields[FakeTopdeskClient.RemovalField] = t ? "true" : "false";
        return p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, $"{product} {version} {Guid.NewGuid():N}"[..40], fields, None);
    }

    private static Task<SoftwareVersionEntity> VersionAsync(Pipeline p, string product, string version) => p.QueryAsync(db =>
        db.SoftwareVersions.AsNoTracking().SingleAsync(v => v.Version == version && db.SoftwareProducts.Any(x => x.Id == v.ProductId && x.DisplayName == product)));

    private static int Creates(Pipeline p, string product, string version) => p.Topdesk.Writes.Count(w =>
        w.Kind == "create" && w.Payload.GetValueOrDefault("product") == product && w.Payload.GetValueOrDefault("version") == version);

    [Fact]
    public async Task An_asset_with_the_same_product_version_and_publisher_is_used()
    {
        var (product, version, publisher) = await WantedAsync();
        await using var p = await Pipeline.CreateAsync(live: true);
        var asset = await AddAsync(p, product.ToUpperInvariant(), version, publisher!.ToLowerInvariant());

        var run = await p.RunAsync();

        var v = await VersionAsync(p, product, version);
        Assert.Equal((asset, true), (v.TopdeskAssetId, v.Adopted));
        Assert.Equal(0, Creates(p, product, version));
        Assert.Contains("found in TOPdesk and used", run.Summary);
        Assert.NotEmpty(p.Topdesk.GetGrid(asset, FakeTopdeskClient.InstalledOnGridField));   // its device list is kept up to date
    }

    [Fact]
    public async Task An_asset_with_more_zeros_at_the_end_of_the_version_is_used_when_none_has_it_as_reported()
    {
        var (product, version, publisher) = await WantedAsync();
        foreach (var exactToo in new[] { false, true })
        {
            await using var p = await Pipeline.CreateAsync(live: true);
            var longer = await AddAsync(p, product, version + ".0", publisher);
            var exact = exactToo ? await AddAsync(p, product, version, publisher) : null;
            var made = Creates(p, product, version);   // by this test

            await p.RunAsync();

            var v = await VersionAsync(p, product, version);
            Assert.Equal((exact ?? longer, true), (v.TopdeskAssetId, v.Adopted));
            Assert.Equal(made, Creates(p, product, version));
        }
    }

    [Fact]
    public async Task It_is_found_in_dry_run_too_and_nothing_is_planned_for_it()
    {
        var (product, version, publisher) = await WantedAsync();
        await using var p = await Pipeline.CreateAsync();
        var asset = await AddAsync(p, product, version, publisher);

        await p.RunAsync();

        var v = await VersionAsync(p, product, version);
        Assert.Equal(asset, v.TopdeskAssetId);
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Key == "sw-create:" + v.Id.ToString())));
    }

    [Fact]
    public async Task An_asset_of_another_publisher_is_not_used_and_one_without_a_publisher_is()
    {
        var (product, version, _) = await WantedAsync();
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            await AddAsync(p, product, version, "Somebody Else Ltd");
            await p.RunAsync();
            Assert.False((await VersionAsync(p, product, version)).Adopted);
            Assert.Equal(2, Creates(p, product, version));   // the one above and TopFeed's own
        }
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            var asset = await AddAsync(p, product, version, null);
            await p.RunAsync();
            Assert.Equal(asset, (await VersionAsync(p, product, version)).TopdeskAssetId);
        }
    }

    [Fact]
    public async Task An_asset_whose_publisher_has_a_legal_form_is_used_unless_one_has_the_same_spelling()
    {
        var (product, version, publisher) = await WantedAsync();
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            var asset = await AddAsync(p, product, version, publisher + " GmbH");
            await p.RunAsync();
            Assert.Equal(asset, (await VersionAsync(p, product, version)).TopdeskAssetId);
            Assert.Equal(1, Creates(p, product, version));   // the one made by hand
        }
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            await AddAsync(p, product, version, publisher + " GmbH");
            var same = await AddAsync(p, product, version, publisher);
            await p.RunAsync();
            Assert.Equal(same, (await VersionAsync(p, product, version)).TopdeskAssetId);
        }
    }

    [Fact]
    public async Task An_asset_with_the_publisher_in_front_of_the_name_is_used_unless_one_has_the_same_name()
    {
        var (product, version, publisher) = await WantedAsync();
        var other = product.StartsWith(publisher + " ", StringComparison.OrdinalIgnoreCase) ? product[(publisher!.Length + 1)..] : $"{publisher} {product}";
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            var asset = await AddAsync(p, other, version, publisher);
            await p.RunAsync();
            Assert.Equal(asset, (await VersionAsync(p, product, version)).TopdeskAssetId);
            Assert.Equal(0, Creates(p, product, version));
        }
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            await AddAsync(p, other, version, publisher);
            var same = await AddAsync(p, product, version, publisher);
            await p.RunAsync();
            Assert.Equal(same, (await VersionAsync(p, product, version)).TopdeskAssetId);
        }
        // Another publisher's, or one without a publisher: only the same name counts then.
        await using (var p = await Pipeline.CreateAsync(live: true))
        {
            await AddAsync(p, other, version, "Somebody Else Ltd");
            await AddAsync(p, other, version, null);
            await p.RunAsync();
            Assert.False((await VersionAsync(p, product, version)).Adopted);
            Assert.Equal(1, Creates(p, product, version));
        }
    }

    [Fact]
    public async Task Several_that_fit_are_shown_and_none_is_chosen_or_created()
    {
        var (product, version, publisher) = await WantedAsync();
        await using var p = await Pipeline.CreateAsync(live: true);
        var first = await AddAsync(p, product, version, publisher);
        var second = await AddAsync(p, product, version, publisher);

        var run = await p.RunAsync();

        var v = await VersionAsync(p, product, version);
        Assert.Null(v.TopdeskAssetId);
        Assert.Equal(2, Creates(p, product, version));   // only the two made by hand
        Assert.Contains("exist several times in TOPdesk", run.Summary);
        var shown = await p.QueryAsync(db => db.PendingChanges.SingleAsync(c => c.Key == "sw-create:" + v.Id.ToString()));
        Assert.Contains("2 software assets", shown.Error);

        // One is deleted by hand: the next run takes the other.
        await p.Topdesk.DeleteAssetAsync(second, None);
        await p.RunAsync();
        Assert.Equal(first, (await VersionAsync(p, product, version)).TopdeskAssetId);
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Key == "sw-create:" + v.Id.ToString())));
    }

    [Fact]
    public async Task An_archived_one_only_counts_when_there_is_no_other()
    {
        var (product, version, publisher) = await WantedAsync();
        await using var p = await Pipeline.CreateAsync(live: true);
        var archived = await AddAsync(p, product, version, publisher);
        await p.Topdesk.ArchiveAssetAsync(archived, null, None);
        var active = await AddAsync(p, product, version, publisher);

        await p.RunAsync();

        Assert.Equal(active, (await VersionAsync(p, product, version)).TopdeskAssetId);
    }

    [Fact]
    public async Task The_checkbox_of_a_found_asset_stays_as_it_is()
    {
        var (product, version, publisher) = await WantedAsync();
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareRemovalFieldId = FakeTopdeskClient.RemovalField }, "test");
        var asset = await AddAsync(p, product, version, publisher, ticked: false);

        await p.RunAsync();
        await p.RunAsync();

        Assert.Equal("false", (await p.Topdesk.GetAssetAsync(asset, None))!.Fields[FakeTopdeskClient.RemovalField]);
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Target == asset && w.Kind != "create" && w.Payload.ContainsKey(FakeTopdeskClient.RemovalField));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_found_asset_is_only_removed_while_its_checkbox_is_ticked(bool ticked)
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareRemovalFieldId = FakeTopdeskClient.RemovalField }, "test");
        // "Only software marked for removal" off: assets TopFeed created go, a found one still needs the tick.
        await settings.SetAsync(SettingKeys.Rules, await settings.RulesAsync() with { SoftwareRemoval = SoftwareRemoval.Delete, SoftwareRemoveAfterDays = 30, SoftwareRemoveOnlyMarked = false }, "test");
        var asset = await AddAsync(p, "Gone Tool", "1.0", null, ticked);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|gone tool", DisplayName = "Gone Tool", CreatedAt = now };
            db.SoftwareProducts.Add(product);
            db.SoftwareVersions.Add(new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = "1.0", TopdeskAssetId = asset, Adopted = true, CreatedAt = now, EmptySince = now.AddDays(-40), SourcesCsv = "Intune" });
            await db.SaveChangesAsync();
        }

        await p.RunAsync();

        Assert.Equal(ticked, await p.Topdesk.GetAssetAsync(asset, None) is null);
    }
}
