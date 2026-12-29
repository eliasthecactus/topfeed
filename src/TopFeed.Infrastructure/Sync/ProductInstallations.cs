using Microsoft.EntityFrameworkCore;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <param name="Devices">TOPdesk assets with this version.</param>
/// <param name="Unlinked">Machines that report it but have no TOPdesk asset yet.</param>
/// <param name="Missing">Of <paramref name="Devices"/>: the newest reports no longer list it there.</param>
/// <param name="InTopdesk">A TOPdesk software asset exists for the version.</param>
public sealed record ProductVersion(string Version, int Devices, int Unlinked, int Missing, bool InTopdesk);

/// <summary>One version of the product on one machine: a TOPdesk asset, or a machine that is not linked to one yet.</summary>
/// <param name="VersionOrder">Position of the version, newest first: 24.10 before 24.9, which sorting as text gets wrong.</param>
/// <param name="InstalledOn">When the version was installed or last updated, where a source says so.</param>
/// <param name="FirstReportedAt">Since when TopFeed knows the product on the device; null for a machine without an asset, whose list is made anew in every run.</param>
/// <param name="AlreadyThere">It was installed then or at any time before.</param>
public sealed record ProductInstall(Guid? DeviceId, Guid? ClusterId, string Name, string Version, int VersionOrder, string? TemplateKey, string? Status, bool Archived,
    string Source, DateTimeOffset? LastSeen, DateTimeOffset? MissingSince, int MissingCount,
    DateOnly? InstalledOn = null, DateTimeOffset? FirstReportedAt = null, bool AlreadyThere = false);

/// <summary>
/// Everything about one product of the software catalog: its versions and where they are installed. Counted like the
/// catalog: a device with two versions is in both and counts once.
/// </summary>
public sealed record ProductInstallations(SoftwareProductEntity Product, IReadOnlyList<ProductVersion> Versions, IReadOnlyList<ProductInstall> Installs)
{
    public int Devices => Installs.Where(i => i.DeviceId is not null).Select(i => i.DeviceId).Distinct().Count();
    public int Unlinked => Installs.Where(i => i.ClusterId is not null).Select(i => i.ClusterId).Distinct().Count();

    /// <summary>Null when the catalog has no such product (any more): unused ones are removed, equal ones merged.</summary>
    public static async Task<ProductInstallations?> LoadAsync(TopFeedDbContext db, Guid productId, CancellationToken ct = default)
    {
        var product = await db.SoftwareProducts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, ct);
        if (product is null) return null;
        var versions = (await db.SoftwareVersions.AsNoTracking().Where(v => v.ProductId == productId).Select(v => new { v.Id, v.Version, v.TopdeskAssetId }).ToListAsync(ct))
            .OrderByDescending(v => v.Version, Comparer<string>.Create(ExploreEngine.NaturalCompare)).ToList();
        var order = versions.Select((v, i) => (v.Id, i)).ToDictionary(x => x.Id, x => x.i);

        var linked = await (from s in db.DeviceSoftware.AsNoTracking()
                            join v in db.SoftwareVersions.AsNoTracking() on s.VersionId equals v.Id
                            join d in db.Devices.AsNoTracking() on s.DeviceId equals d.Id
                            where v.ProductId == productId
                            select new { s.VersionId, v.Version, s.DeviceId, d.TopdeskName, d.TemplateKey, d.TopdeskStatus, d.TopdeskArchived, s.Source, s.LastSeenAt, s.MissingSince, s.MissingCount,
                                         s.InstalledOn, s.FirstReportedAt, s.AlreadyThere }).ToListAsync(ct);
        var unlinked = await (from s in db.ClusterSoftware.AsNoTracking()
                              join v in db.SoftwareVersions.AsNoTracking() on s.VersionId equals v.Id
                              join c in db.UnknownClusters.AsNoTracking() on s.ClusterId equals c.Id
                              where v.ProductId == productId
                              select new { s.VersionId, v.Version, s.ClusterId, c.Hostname, c.Serial, s.Source, s.LastSeenAt, s.InstalledOn }).ToListAsync(ct);

        // A version that appeared between the two questions has no place yet: it goes last.
        var installs = linked.Select(i => new ProductInstall(i.DeviceId, null, i.TopdeskName, i.Version, order.GetValueOrDefault(i.VersionId, versions.Count), i.TemplateKey, i.TopdeskStatus, i.TopdeskArchived,
                i.Source, i.LastSeenAt, i.MissingSince, i.MissingCount, i.InstalledOn, i.FirstReportedAt, i.AlreadyThere))
            .Concat(unlinked.Select(i => new ProductInstall(null, i.ClusterId, NullIfEmpty(i.Hostname) ?? NullIfEmpty(i.Serial) ?? "Unnamed machine", i.Version, order.GetValueOrDefault(i.VersionId, versions.Count), null, null, false,
                i.Source, i.LastSeenAt, null, 0, i.InstalledOn)))
            .OrderBy(i => i.Name, Comparer<string>.Create(ExploreEngine.NaturalCompare)).ThenBy(i => i.VersionOrder).ToList();

        var onDevices = linked.ToLookup(i => i.VersionId);
        var onUnlinked = unlinked.ToLookup(i => i.VersionId);
        return new ProductInstallations(product,
            versions.Select(v => new ProductVersion(v.Version, onDevices[v.Id].Count(), onUnlinked[v.Id].Count(), onDevices[v.Id].Count(i => i.MissingSince is not null), v.TopdeskAssetId is not null)).ToList(),
            installs);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
