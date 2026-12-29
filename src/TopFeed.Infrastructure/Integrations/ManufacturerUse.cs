using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Classification;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Integrations;

/// <summary>Devices of one manufacturer that have the same support page.</summary>
/// <param name="Example">The name of one of them, with which an address can be tried. It has a serial number if any of them has one.</param>
public sealed record ManufacturerUse(string Manufacturer, bool Server, int Devices, string Example, string? Model, string? Serial)
{
    private sealed record Row(string Name, string DeviceType, string? DeviceClass, string? ServerType, string Manufacturer, string? Model, string? Serial);

    /// <summary>The manufacturers in the inventory, without virtual machines, those with the most devices first.</summary>
    public static async Task<IReadOnlyList<ManufacturerUse>> LoadAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<Row>($"""
            select topdesk_name as name, device_type, device_class, server_type, merged_json -> 'manufacturer' ->> 'value' as manufacturer,
                   merged_json -> 'model' ->> 'value' as model, merged_json -> 'serial_number' ->> 'value' as serial
            from devices
            where topdesk_read_at is not null and not topdesk_archived and coalesce(trim(merged_json -> 'manufacturer' ->> 'value'), '') <> ''
            order by last_seen_at desc nulls last, topdesk_name
            """).ToListAsync(ct);
        var none = new SupportLinksConfig();
        return rows.Where(r => !DeviceLinkList.IsVirtual(r.DeviceClass, r.ServerType))
            .Select(r => (Row: r, Server: r.DeviceType == nameof(DeviceType.Server), Name: r.Manufacturer.Trim()))
            .GroupBy(r => (Name: r.Name.ToUpperInvariant(), Page: SupportPages.BuiltInFor(r.Name, r.Row.Model, r.Server)?.Key))
            .Select(g =>
            {
                var example = g.OrderByDescending(r => SupportPages.Of(none, r.Name, r.Row.Model, r.Row.Serial, r.Server) is not null)
                    .ThenByDescending(r => SerialNormalizer.Normalize(r.Row.Serial) is not null).First();
                return new ManufacturerUse(example.Name, example.Server, g.Count(), example.Row.Name, example.Row.Model, example.Row.Serial);
            })
            .OrderByDescending(m => m.Devices).ThenBy(m => m.Manufacturer, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
