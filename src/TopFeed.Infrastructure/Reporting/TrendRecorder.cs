using Microsoft.EntityFrameworkCore;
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

    /// <summary>The measures TopFeed puts into words itself, with their field in Explore. A device nobody reports the value of counts under "".</summary>
    private static readonly (string Measure, string Field)[] Security =
    [
        (Encryption, ExploreFields.Encryption), (Tpm, ExploreFields.Tpm), (SecureBoot, ExploreFields.SecureBoot), (BiosPassword, ExploreFields.BiosPassword), (Compliance, ExploreFields.Compliance),
    ];

    private sealed record CountRow(string Measure, string Value, int Count);

    public static DateOnly DayOf(DateTimeOffset now) => DateOnly.FromDateTime(now.ToLocalTime().DateTime);

    /// <summary>The Monday of the week a day is in.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    public static async Task RecordAsync(TopFeedDbContext db, TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct)
    {
        var day = DayOf(now);
        var week = WeekOf(day);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var counts = await db.Database.SqlQuery<CountRow>($"""
            with d as materialized (
                select id, template_key, left(trim(topdesk_status), 200) as status, activity_state,
                       nullif(left(trim(merged_json -> 'os_name' ->> 'value'), 200), '') as os,
                       nullif(left(trim(merged_json -> 'os_version' ->> 'value'), 200), '') as os_version
                from devices where topdesk_read_at is not null and not topdesk_archived)
            select {OperatingSystem} as measure, coalesce(os, '') as value, count(*)::int as count from d group by 2
            union all
            select {OperatingSystemVersion}, case when right(os, length(os_version) + 1) = ' ' || os_version then os else concat_ws(' ', os, os_version) end, count(*)::int from d group by 2
            union all
            select {Template}, coalesce(template_key, ''), count(*)::int from d group by 2
            union all
            select {Status}, coalesce(status, ''), count(*)::int from d group by 2
            union all
            select {Activity}, coalesce(activity_state, ''), count(*)::int from d group by 2
            union all
            select {Source}, r.source, count(distinct d.id)::int from d join source_records r on r.device_id = d.id where not r.is_deleted group by 2
            union all
            select {OpenAlerts}, type, count(*)::int from alerts where status = 'open' group by 2
            """).ToListAsync(ct);

        var active = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).Select(d => d.Id).ToListAsync(ct);
        var facts = await DeviceFacts.LoadAsync(db, await DeviceFacts.DrivesAsync(db, ct), ct);
        counts.AddRange(Security.SelectMany(s => active.GroupBy(id => facts.GetValueOrDefault(id)?.GetValueOrDefault(s.Field) ?? "").Select(g => new CountRow(s.Measure, g.Key, g.Count()))));

        await db.TrendCounts.Where(t => t.Day == day).ExecuteDeleteAsync(ct);
        // Two templates with the same name are one line in a report.
        db.TrendCounts.AddRange(counts
            .GroupBy(c => (c.Measure, Value: c.Measure == Template ? mapping.Template(c.Value)?.Name ?? c.Value : c.Value))
            .Select(g => new TrendCountEntity { Day = day, Measure = g.Key.Measure, Value = g.Key.Value, Count = g.Sum(c => c.Count) }));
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
}
