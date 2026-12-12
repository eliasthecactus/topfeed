using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

/// <summary>The catalog keeps product names current and drops products that nothing reports any more.</summary>
[Collection("pipeline")]
public sealed class SoftwareCatalogTests
{
    [Fact]
    public async Task Unused_products_go_tracked_decisions_and_TOPdesk_assets_stay_and_stale_names_are_renamed()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        Guid unused = Guid.CreateVersion7(), excluded = Guid.CreateVersion7(), withAsset = Guid.CreateVersion7();
        Guid renamed;
        string cleanName;
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            db.SoftwareProducts.AddRange(
                new SoftwareProductEntity { Id = unused, ProductKey = "name:|gone tool", DisplayName = "Gone Tool", CreatedAt = now },
                new SoftwareProductEntity { Id = excluded, ProductKey = "name:|not tracked", DisplayName = "Not Tracked", Excluded = true, CreatedAt = now },
                new SoftwareProductEntity { Id = withAsset, ProductKey = "name:|in topdesk", DisplayName = "In TOPdesk", CreatedAt = now });
            db.SoftwareVersions.AddRange(
                new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = unused, Version = "1.0", CreatedAt = now },
                new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = withAsset, Version = "2.0", TopdeskAssetId = "SW-1", CreatedAt = now });
            // A product that devices report, stored under a name the current rules would clean.
            var reported = await db.SoftwareProducts.Where(x => db.SoftwareVersions.Any(v => v.ProductId == x.Id && db.DeviceSoftware.Any(s => s.VersionId == v.Id)))
                .OrderBy(x => x.DisplayName).FirstAsync();
            renamed = reported.Id;
            cleanName = reported.DisplayName;
            reported.DisplayName += " 9.9.9 (current user)";
            await db.SaveChangesAsync();
            await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true));
        }

        await p.RunAsync();

        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var ids = await db.SoftwareProducts.Select(x => x.Id).ToListAsync();
            Assert.DoesNotContain(unused, ids);
            Assert.Contains(excluded, ids);
            Assert.Contains(withAsset, ids);
            Assert.Equal(cleanName, (await db.SoftwareProducts.SingleAsync(x => x.Id == renamed)).DisplayName);
        }
    }
}
