using Microsoft.EntityFrameworkCore;
using TopFeed.Host.Components.Pages;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>The page of one product: its versions, and every device that has it.</summary>
[Collection("pipeline")]
public sealed class SoftwareDetailTests
{
    [Fact]
    public async Task Every_product_has_the_numbers_of_the_catalog()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var products = await db.SoftwareProducts.AsNoTracking().Select(x => x.Id).ToListAsync();
        Assert.NotEmpty(products);
        var unlinked = 0;
        foreach (var id in products)
        {
            var page = (await ProductInstallations.LoadAsync(db, id))!;
            var versions = db.SoftwareVersions.Where(v => v.ProductId == id);
            Assert.Equal(await versions.CountAsync(), page.Versions.Count);
            Assert.Equal(await db.DeviceSoftware.Where(s => versions.Any(v => v.Id == s.VersionId)).Select(s => s.DeviceId).Distinct().CountAsync(), page.Devices);
            Assert.Equal(await db.ClusterSoftware.Where(s => versions.Any(v => v.Id == s.VersionId)).Select(s => s.ClusterId).Distinct().CountAsync(), page.Unlinked);
            Assert.Equal(page.Installs.Count, page.Versions.Sum(v => v.Devices + v.Unlinked));
            // Either a TOPdesk asset or a machine without one, never both or neither.
            Assert.All(page.Installs, i => Assert.True(i.DeviceId is null != i.ClusterId is null));
            unlinked += page.Unlinked;
        }
        Assert.True(unlinked > 0, "the demo data has machines that are not in TOPdesk");
    }

    [Fact]
    public async Task A_device_with_two_versions_is_in_both_and_counts_once_and_the_newest_version_is_first()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).OrderBy(d => d.TopdeskName).Take(2).ToListAsync();
        var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|detail tool", DisplayName = "Detail Tool", CreatedAt = now };
        var versions = new[] { "24.9", "24.10", "3.0", "unknown" }.ToDictionary(v => v, v => new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = v, CreatedAt = now });
        versions["24.9"].TopdeskAssetId = "asset";
        db.SoftwareProducts.Add(product);
        db.SoftwareVersions.AddRange(versions.Values);
        db.DeviceSoftware.AddRange(
            new DeviceSoftwareEntity { DeviceId = devices[0].Id, VersionId = versions["24.9"].Id, Source = "PushAgent", LastSeenAt = now, MissingSince = now.AddDays(-2), MissingCount = 1 },
            new DeviceSoftwareEntity { DeviceId = devices[0].Id, VersionId = versions["24.10"].Id, Source = "PushAgent", LastSeenAt = now },
            new DeviceSoftwareEntity { DeviceId = devices[1].Id, VersionId = versions["24.9"].Id, Source = "Intune", LastSeenAt = now });
        await db.SaveChangesAsync();

        var page = (await ProductInstallations.LoadAsync(db, product.Id))!;
        Assert.Equal(2, page.Devices);
        Assert.Equal(["24.10", "24.9", "3.0"], page.Versions.Select(v => v.Version).Where(v => v != "unknown"));
        var old = page.Versions.Single(v => v.Version == "24.9");
        Assert.Equal((2, 0, 1, true), (old.Devices, old.Unlinked, old.Missing, old.InTopdesk));
        // Only the catalog still has this one: shown, with no device.
        Assert.Equal((0, false), page.Versions.Where(v => v.Version == "3.0").Select(v => (v.Devices, v.InTopdesk)).Single());

        Assert.Equal([(devices[0].Id, "24.10"), (devices[0].Id, "24.9"), (devices[1].Id, "24.9")], page.Installs.Select(i => (i.DeviceId!.Value, i.Version)));
        var row = page.Installs[1];
        Assert.Equal((devices[0].TopdeskName, devices[0].TemplateKey, devices[0].TopdeskStatus, "PushAgent", 1), (row.Name, row.TemplateKey, row.Status, row.Source, row.MissingCount));
        Assert.NotNull(row.MissingSince);
        Assert.True(page.Installs[0].VersionOrder < row.VersionOrder);
    }

    [Fact]
    public async Task A_product_that_is_gone_is_none()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        Assert.Null(await ProductInstallations.LoadAsync(db, Guid.CreateVersion7()));
    }

    [Fact]
    public void The_version_stands_in_the_address_as_text()
    {
        var id = Guid.Parse("0b5a3c1e-7d0c-4f4e-9d59-2f6a3b0c9e11");
        Assert.Equal("software/0b5a3c1e-7d0c-4f4e-9d59-2f6a3b0c9e11", SoftwareDetail.Href(id));
        Assert.Equal("software/0b5a3c1e-7d0c-4f4e-9d59-2f6a3b0c9e11?version=1.0%2Bbuild%20%26%202", SoftwareDetail.Href(id, "1.0+build & 2"));
    }
}
