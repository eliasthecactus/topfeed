using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Dns;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Reporting;

/// <summary>A TOPdesk asset TopFeed had not read before.</summary>
public sealed record NewAsset
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? TemplateKey { get; init; }
    public string? Status { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public required DateTimeOffset At { get; init; }
}

/// <param name="PointsTo">Its addresses, or the name an alias (CNAME) points to.</param>
/// <param name="Devices">The devices it leads to; empty when no TOPdesk asset has the address.</param>
public sealed record NewDnsName(string Name, string Zone, DnsType Type, string PointsTo, IReadOnlyList<(Guid Id, string Name)> Devices, DateTimeOffset At);

public sealed record NewProduct
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? Publisher { get; init; }
    public required int Devices { get; init; }
    public required DateTimeOffset At { get; init; }
}

/// <summary>A version that did not come together with its product.</summary>
public sealed record NewVersion
{
    public required Guid ProductId { get; init; }
    public required string Product { get; init; }
    public string? Publisher { get; init; }
    public required string Version { get; init; }
    public required int Devices { get; init; }
    public required DateTimeOffset At { get; init; }
}

/// <summary>A product on a device that did not have it before.</summary>
public sealed record NewInstallation
{
    public required Guid DeviceId { get; init; }
    public required string Device { get; init; }
    public required Guid ProductId { get; init; }
    public required string Product { get; init; }
    public string? Publisher { get; init; }
    public required string Version { get; init; }
    public DateOnly? InstalledOn { get; init; }
    public required string Source { get; init; }
    public required DateTimeOffset At { get; init; }
}

public sealed record NewsCounts(int Assets, int DnsNames, int Products, int Versions, int Installations);

/// <summary>
/// What came into the inventory lately. Nothing that was there before counts: not what the first read of a template, a zone,
/// a device or a source brought, and not what was only merged or got another name.
/// </summary>
public static class InventoryNews
{
    /// <summary>Start of a period: today since midnight, else so many days back from now.</summary>
    public static DateTimeOffset Since(int days, DateTimeOffset now)
    {
        if (days > 1) return now.AddDays(-days);
        var midnight = LocalTime.Today(now).ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, LocalTime.Zone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    private static IQueryable<DeviceEntity> Current(TopFeedDbContext db) => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived);

    public static IQueryable<NewAsset> Assets(TopFeedDbContext db, DateTimeOffset since) => Current(db).Where(d => !d.AlreadyThere && d.CreatedAt >= since)
        .Select(d => new NewAsset { Id = d.Id, Name = d.TopdeskName, TemplateKey = d.TemplateKey, Status = d.TopdeskStatus, LastSeenAt = d.LastSeenAt, At = d.CreatedAt });

    /// <summary>In the catalog since then, and on no device that had it before.</summary>
    private static IQueryable<SoftwareProductEntity> ProductsOf(TopFeedDbContext db, DateTimeOffset since)
    {
        // Known since before the period, or found in the first list of an asset that is not new itself.
        var before = from s in db.DeviceSoftware
                     join v in db.SoftwareVersions on s.VersionId equals v.Id
                     join d in db.Devices on s.DeviceId equals d.Id
                     where s.FirstReportedAt < since || s.AlreadyThere && (d.AlreadyThere || d.CreatedAt < since)
                     select v.ProductId;
        return db.SoftwareProducts.AsNoTracking().Where(p => !p.Excluded && p.CreatedAt >= since && !before.Contains(p.Id));
    }

    public static IQueryable<NewProduct> Products(TopFeedDbContext db, DateTimeOffset since) => ProductsOf(db, since)
        .Select(p => new NewProduct
        {
            Id = p.Id, Name = p.DisplayName, Publisher = p.Publisher, At = p.CreatedAt,
            Devices = (from s in db.DeviceSoftware join v in db.SoftwareVersions on s.VersionId equals v.Id join d in Current(db) on s.DeviceId equals d.Id where v.ProductId == p.Id select s.DeviceId).Distinct().Count(),
        }).Where(p => p.Devices > 0);

    public static IQueryable<NewVersion> Versions(TopFeedDbContext db, DateTimeOffset since)
    {
        var before = from s in db.DeviceSoftware
                     join d in db.Devices on s.DeviceId equals d.Id
                     where s.VersionAlreadyThere && (d.AlreadyThere || d.CreatedAt < since)
                     select s.VersionId;
        var products = ProductsOf(db, since).Select(p => p.Id);
        return (from v in db.SoftwareVersions.AsNoTracking()
                join p in db.SoftwareProducts.AsNoTracking() on v.ProductId equals p.Id
                where v.CreatedAt >= since && !p.Excluded && !before.Contains(v.Id)
                      // What came with a new product is no news of its own. A later update is, however long the period.
                      && !(products.Contains(p.Id) && v.CreatedAt < p.CreatedAt.AddHours(1))
                select new NewVersion
                {
                    ProductId = p.Id, Product = p.DisplayName, Publisher = p.Publisher, Version = v.Version, At = v.CreatedAt,
                    Devices = (from s in db.DeviceSoftware join d in Current(db) on s.DeviceId equals d.Id where s.VersionId == v.Id select s.DeviceId).Count(),
                }).Where(v => v.Devices > 0);
    }

    public static IQueryable<NewInstallation> Installations(TopFeedDbContext db, DateTimeOffset since) =>
        from s in db.DeviceSoftware.AsNoTracking()
        join v in db.SoftwareVersions.AsNoTracking() on s.VersionId equals v.Id
        join p in db.SoftwareProducts.AsNoTracking() on v.ProductId equals p.Id
        join d in Current(db) on s.DeviceId equals d.Id
        where !s.AlreadyThere && s.FirstReportedAt >= since && s.MissingSince == null
        select new NewInstallation
        {
            DeviceId = d.Id, Device = d.TopdeskName, ProductId = p.Id, Product = p.DisplayName, Publisher = p.Publisher, Version = v.Version,
            InstalledOn = s.InstalledOn, Source = s.Source, At = s.FirstReportedAt,
        };

    /// <summary>The new names, the newest first. A zone that two integrations read gives each name once.</summary>
    public static async Task<List<NewDnsName>> DnsNamesAsync(TopFeedDbContext db, DateTimeOffset since, CancellationToken ct = default)
    {
        var found = (await db.DnsZones.AsNoTracking().Where(z => z.NewsJson != null).ToListAsync(ct)).SelectMany(z =>
        {
            var news = (Json.TryRead<DnsNews>(z.NewsJson)?.Since ?? new Dictionary<string, DateTimeOffset>()).Where(n => n.Value >= since).ToDictionary();
            if (news.Count == 0) return [];
            return (Json.TryRead<List<DnsEntry>>(z.EntriesJson) ?? []).Where(e => !e.Dynamic && news.ContainsKey(e.Name)).Select(e => (z.Zone, Entry: e, At: news[e.Name]));
        }).GroupBy(e => (e.Zone, e.Entry.Name)).ToList();
        if (found.Count == 0) return [];
        var devices = (await Current(db).Where(d => d.DnsNamesJson != null).Select(d => new { d.Id, d.TopdeskName, d.DnsNamesJson }).ToListAsync(ct))
            .SelectMany(d => (Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? []).Select(n => (n.Zone, n.Name, Device: (d.Id, d.TopdeskName))))
            .ToLookup(n => (n.Zone, n.Name), n => n.Device);
        return found.Select(g => new NewDnsName(g.Key.Name, g.Key.Zone, g.First().Entry.Type, string.Join(", ", g.Select(e => e.Entry.Value).Distinct().Order(StringComparer.Ordinal)),
                [.. devices[g.Key].Distinct().OrderBy(d => d.TopdeskName, StringComparer.OrdinalIgnoreCase)], g.Min(e => e.At)))
            .OrderByDescending(n => n.At).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
    }

    public static async Task<NewsCounts> CountAsync(TopFeedDbContext db, DateTimeOffset since, CancellationToken ct = default) => new(
        await Assets(db, since).CountAsync(ct), (await DnsNamesAsync(db, since, ct)).Count, await Products(db, since).CountAsync(ct),
        await Versions(db, since).CountAsync(ct), await Installations(db, since).CountAsync(ct));
}
