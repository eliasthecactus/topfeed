using TopFeed.Core.Software;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Keeps the software catalog tidy: current product names and no products that nothing reports any more.</summary>
public static class ProductCatalog
{
    /// <summary>
    /// Brings a stored product's name and publisher up to date with what is reported now. Only when the stored values
    /// are worse, so two sources that name a product differently do not rename it back and forth: a missing publisher,
    /// a name the current name rules would clean ("DBeaver 25.0.5 (current user)"), a name that is the reported one
    /// plus a leftover ("7-Zip 23.01 ( edition)", stored by earlier rules, for "7-Zip"), or a Store package's identity
    /// name ("Microsoft.PowerAutomateDesktop") where a readable name is reported now. A name only ever gets shorter or
    /// readable, so it settles.
    /// </summary>
    public static void Refresh(TopFeedDbContext db, SoftwareProductEntity product, ProductKey reported)
    {
        var stored = product.DisplayName;
        var name = stored != reported.DisplayName && reported.DisplayName.Length > 0
                   && (SoftwareNormalizer.CleanName(stored) != stored
                       || stored.StartsWith(reported.DisplayName + " ", StringComparison.OrdinalIgnoreCase)
                       || IsPackageIdentity(stored) && !IsPackageIdentity(reported.DisplayName));
        var publisher = product.Publisher is null && reported.Publisher is not null;
        if (!name && !publisher) return;
        db.Tracked(product);
        if (name) product.DisplayName = reported.DisplayName;
        if (publisher) product.Publisher = reported.Publisher;
    }

    private static bool IsPackageIdentity(string name) => !name.Contains(' ') && name.Contains('.');

    /// <summary>
    /// Removes versions that no device reports and that have no TOPdesk software asset, then products left without
    /// versions. A product that is no longer tracked stays, so the decision is kept. Versions with a TOPdesk asset
    /// stay as well: the software step keeps their status in TOPdesk up to date. Returns the products removed.
    /// </summary>
    public static async Task<int> RemoveUnusedAsync(TopFeedDbContext db, CancellationToken ct)
    {
        await db.SoftwareVersions
            .Where(v => v.TopdeskAssetId == null
                        && !db.DeviceSoftware.Any(s => s.VersionId == v.Id)
                        && !db.ClusterSoftware.Any(s => s.VersionId == v.Id))
            .ExecuteDeleteAsync(ct);
        return await db.SoftwareProducts
            .Where(p => !p.Excluded && !db.SoftwareVersions.Any(v => v.ProductId == p.Id))
            .ExecuteDeleteAsync(ct);
    }
}
