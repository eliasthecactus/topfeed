using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ProductMergeTests
{
    [Fact]
    public void A_product_reported_under_another_key_is_found_by_its_name_and_publisher()
    {
        var stored = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:7-zip|7-zip", DisplayName = "7-Zip", Publisher = "7-Zip" };
        var index = ProductCatalog.Index([stored]);
        Assert.True(ProductCatalog.TryFind(index, new ProductKey("msi:23170f69-40c1-2702-2301-000001000000", "7-Zip", "7-Zip"), out var found));
        Assert.Same(stored, found);
        Assert.False(ProductCatalog.TryFind(index, new ProductKey("msi:x", "7-Zip", "Igor Pavlov"), out _));
    }

    [Fact]
    public async Task Products_of_the_same_name_become_one_with_the_installations_and_the_TOPdesk_asset_of_both()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var kept = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null && v.InstallCount > 0).OrderBy(v => v.Id).FirstAsync());
        var product = await p.QueryAsync(db => db.SoftwareProducts.FirstAsync(x => x.Id == kept.ProductId));
        var device = await p.QueryAsync(db => db.Devices.Where(d => !db.DeviceSoftware.Any(s => s.DeviceId == d.Id && s.VersionId == kept.Id) && d.TopdeskReadAt != null)
            .OrderBy(d => d.Id).Select(d => d.Id).FirstAsync());

        // The same product under an MSI key, created later: the same version on another device, and a version of its own.
        Guid twin = Guid.CreateVersion7(), sameVersion = Guid.CreateVersion7(), ownVersion = Guid.CreateVersion7();
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.Add(new SoftwareProductEntity { Id = twin, ProductKey = "msi:twin", DisplayName = product.DisplayName.ToUpperInvariant(), Publisher = product.Publisher, CreatedAt = DateTimeOffset.UtcNow });
            db.SoftwareVersions.AddRange(
                new SoftwareVersionEntity { Id = sameVersion, ProductId = twin, Version = kept.Version, SourcesCsv = "Intune", CreatedAt = DateTimeOffset.UtcNow },
                new SoftwareVersionEntity { Id = ownVersion, ProductId = twin, Version = "0.0.1-twin", SourcesCsv = "Intune", CreatedAt = DateTimeOffset.UtcNow });
            db.DeviceSoftware.AddRange(
                new DeviceSoftwareEntity { DeviceId = device, VersionId = sameVersion, Source = "Intune", LastSeenAt = DateTimeOffset.UtcNow },
                new DeviceSoftwareEntity { DeviceId = device, VersionId = ownVersion, Source = "Intune", LastSeenAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });

        var result = await ProductCatalog.MergeSameNamedAsync(await p.DbFactory.CreateDbContextAsync(), CancellationToken.None);
        Assert.Equal(1, result.Merged);
        Assert.Empty(result.LeftInTopdesk);

        await using var db = await p.DbFactory.CreateDbContextAsync();
        Assert.False(await db.SoftwareProducts.AnyAsync(x => x.Id == twin));
        Assert.False(await db.SoftwareVersions.AnyAsync(v => v.Id == sameVersion));
        var after = await db.SoftwareVersions.SingleAsync(v => v.Id == kept.Id);
        Assert.Equal(kept.TopdeskAssetId, after.TopdeskAssetId);
        Assert.Null(after.GridHash);
        Assert.Contains("Intune", after.SourcesCsv.Split(','));
        Assert.True(await db.DeviceSoftware.AnyAsync(s => s.DeviceId == device && s.VersionId == kept.Id));
        Assert.Equal(product.Id, (await db.SoftwareVersions.SingleAsync(v => v.Id == ownVersion)).ProductId);

        // Nothing left to merge: the next run changes nothing.
        Assert.Equal(0, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
    }
}
