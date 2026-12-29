using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Reporting;

/// <summary>
/// Keeps how many devices there were of each kind, one set of numbers per day and for software one per week, so that
/// reports can show a development. The last sync of the day or week counts. Devices are the TOPdesk assets that are not
/// archived, as everywhere in the feed.
/// </summary>
public static class TrendRecorder
{
    /// <summary>What is counted, in the words of the feed. The names are stored: changing one splits its line in reports.</summary>
    public const string OperatingSystem = "Operating system", OperatingSystemVersion = "Operating system version", Template = "Template",
        Status = "Status", Activity = "Activity", Source = "Source", OpenAlerts = "Open alerts",
        Encryption = "Drive encryption", Tpm = "TPM", SecureBoot = "Secure Boot", BiosPassword = "BIOS password", Compliance = "Intune compliance";

    /// <summary>The measures that are fields in Explore too. A device of which nobody reports the value counts under "".</summary>
    private static readonly (string Measure, string Field)[] Facts =
    [
        (OperatingSystem, ExploreFields.Os), (OperatingSystemVersion, ExploreFields.OsVersion),
        (Encryption, ExploreFields.Encryption), (Tpm, ExploreFields.Tpm), (SecureBoot, ExploreFields.SecureBoot), (BiosPassword, ExploreFields.BiosPassword), (Compliance, ExploreFields.Compliance),
    ];

    public static DateOnly DayOf(DateTimeOffset now) => DateOnly.FromDateTime(now.ToLocalTime().DateTime);

    /// <summary>The Monday of the week a day is in.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    public static async Task RecordAsync(TopFeedDbContext db, TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct)
    {
        var day = DayOf(now);
        var week = WeekOf(day);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.TrendCounts.Where(t => t.Day == day).ExecuteDeleteAsync(ct);
        await RespellAsync(db, ct);
        db.TrendCounts.AddRange((await DevicesAsync(db, mapping, ct))
            // Every value once for all devices together and once for the template of the device.
            .SelectMany(v => new[] { v with { Template = "" }, v }.Take(v.Template.Length == 0 ? 1 : 2))
            .GroupBy(v => v).Select(g => new TrendCountEntity { Day = day, Measure = g.Key.Measure, Value = g.Key.Value, Template = g.Key.Template, Count = g.Count() }));
        db.TrendCounts.AddRange(await db.Alerts.Where(a => a.Status == "open").GroupBy(a => a.Type)
            .Select(g => new TrendCountEntity { Day = day, Measure = OpenAlerts, Value = g.Key, Count = g.Count() }).ToListAsync(ct));
        await db.SaveChangesAsync(ct);

        await db.SoftwareTrends.Where(t => t.Week == week).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            insert into software_trends (week, version_id, product, version, devices)
            select {week}, v.id, p.display_name, v.version, count(*)::int
            from device_software s
            join devices d on d.id = s.device_id
            join software_versions v on v.id = s.version_id
            join software_products p on p.id = v.product_id
            where d.topdesk_read_at is not null and not d.topdesk_archived and not p.excluded
            group by v.id, p.display_name, v.version
            """, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Brings the operating systems of earlier days to the spelling of today, so that a line does not end where the names
    /// changed: after the update that brought one spelling, and when a new release gets its name. Counts that then have
    /// the same name are added up. Finds nothing to do on all other days.
    /// </summary>
    private static async Task RespellAsync(TopFeedDbContext db, CancellationToken ct)
    {
        foreach (var (measure, spelling) in new (string, Func<string, string>)[] { (OperatingSystem, v => OsNames.Read(v)?.Short ?? v), (OperatingSystemVersion, OsNames.RespellWithVersion) })
        {
            var values = await db.TrendCounts.Where(t => t.Measure == measure && t.Value != "").Select(t => t.Value).Distinct().ToListAsync(ct);
            foreach (var old in values)
            {
                var value = spelling(old);
                if (value == old) continue;
                await db.Database.ExecuteSqlAsync($"""
                    insert into trend_counts (day, measure, value, template, count)
                    select day, measure, {value}, template, count from trend_counts where measure = {measure} and value = {old}
                    on conflict (day, measure, value, template) do update set count = trend_counts.count + excluded.count
                    """, ct);
                await db.TrendCounts.Where(t => t.Measure == measure && t.Value == old).ExecuteDeleteAsync(ct);
            }
        }
    }

    private sealed record DeviceValue(string Measure, string Value, string Template);

    /// <summary>What there is to count: for every device one value per measure, and one per source that reports it.</summary>
    private static async Task<List<DeviceValue>> DevicesAsync(TopFeedDbContext db, TopdeskMappingConfig mapping, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived)
            .Select(d => new { d.Id, d.TemplateKey, d.TopdeskStatus, d.ActivityState }).ToListAsync(ct);
        var facts = await DeviceFacts.LoadAsync(db, await DeviceFacts.DrivesAsync(db, ct), ct);
        var sources = (await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted).Select(r => new { r.DeviceId, r.Source }).Distinct().ToListAsync(ct))
            .ToLookup(r => r.DeviceId!.Value, r => r.Source);
        var values = new List<DeviceValue>();
        foreach (var d in devices)
        {
            var template = d.TemplateKey ?? "";
            void Add(string measure, string? value) => values.Add(new DeviceValue(measure, value?.Trim() is { Length: > 0 } v ? v[..Math.Min(v.Length, 200)] : "", template));
            // Two templates with the same name are one line in a report.
            Add(Template, mapping.Template(template)?.Name ?? template);
            Add(Status, d.TopdeskStatus);
            Add(Activity, d.ActivityState);
            foreach (var (measure, field) in Facts) Add(measure, facts.GetValueOrDefault(d.Id)?.GetValueOrDefault(field));
            foreach (var source in sources[d.Id]) Add(Source, source);
        }
        return values;
    }
}
