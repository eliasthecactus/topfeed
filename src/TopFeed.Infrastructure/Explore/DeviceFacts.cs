using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Explore;

/// <summary>
/// Operating system, model and security of every device in TopFeed's own words, for Explore, the dashboards and the daily
/// numbers. They come from the merged values, so they are there without a TOPdesk field for them.
/// </summary>
public static class DeviceFacts
{
    private sealed record DriveRow(Guid DeviceId, string Source, string RecordId, DateTimeOffset? LastSeenAt, string? DrivesJson);

    private sealed record MergedRow(Guid Id, string? OsFamily, string? OsName, string? OsVersion, string? OsRelease, string? Manufacturer, string? Model, string? ModelNumber, string? Bitlocker, string? IsEncrypted,
        string? Tpm, string? SecureBoot, string? BiosPassword, string? ComplianceState,
        string? WarrantyEnd, string? WarrantyStart, string? WarrantyName, string? ShippedOn);

    /// <summary>The drives of each device from the source that counts for them. Read alone, because the records hold much more.</summary>
    public static async Task<Dictionary<Guid, IReadOnlyList<Drive>>> DrivesAsync(TopFeedDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DriveRow>($"""
            select device_id, source, record_id, last_seen_at, (normalized_json -> 'drives')::text as drives_json
            from source_records where device_id is not null and not is_deleted and superseded_by is null and normalized_json -> 'drives' is not null
            """).ToListAsync(ct))
        .GroupBy(r => r.DeviceId)
        .Select(g => (g.Key, Drives: DriveList.Choose(g.Select(r => (new SourceRecord { Source = Enum.Parse<SourceKind>(r.Source), RecordId = r.RecordId, Drives = Json.TryRead<List<Drive>>(r.DrivesJson) }, r.LastSeenAt)))?.Drives))
        .Where(d => d.Drives is not null).ToDictionary(d => d.Key, d => d.Drives!);

    /// <summary>By device the values by field key (<see cref="ExploreFields.Os"/> and those after it). What nobody reports is missing.</summary>
    public static async Task<Dictionary<Guid, Dictionary<string, string>>> LoadAsync(TopFeedDbContext db, IReadOnlyDictionary<Guid, IReadOnlyList<Drive>> drives, CancellationToken ct) =>
        (await db.Database.SqlQuery<MergedRow>($"""
            select id, merged_json -> 'os_family' ->> 'value' as os_family, merged_json -> 'os_name' ->> 'value' as os_name, merged_json -> 'os_version' ->> 'value' as os_version,
                   merged_json -> 'os_release' ->> 'value' as os_release,
                   merged_json -> 'manufacturer' ->> 'value' as manufacturer, merged_json -> 'model' ->> 'value' as model,
                   merged_json -> 'model_number' ->> 'value' as model_number,
                   merged_json -> 'bitlocker' ->> 'value' as bitlocker, merged_json -> 'is_encrypted' ->> 'value' as is_encrypted, merged_json -> 'tpm' ->> 'value' as tpm,
                   merged_json -> 'secure_boot' ->> 'value' as secure_boot, merged_json -> 'bios_password' ->> 'value' as bios_password, merged_json -> 'compliance_state' ->> 'value' as compliance_state,
                   merged_json -> 'warranty_end' ->> 'value' as warranty_end, merged_json -> 'warranty_start' ->> 'value' as warranty_start,
                   merged_json -> 'warranty_name' ->> 'value' as warranty_name, merged_json -> 'shipped_on' ->> 'value' as shipped_on
            from devices where topdesk_read_at is not null
            """).ToListAsync(ct))
        .ToDictionary(r => r.Id, r => Of(r, DriveList.SystemVolume(drives.GetValueOrDefault(r.Id) ?? [])?.Encrypted));

    private static Dictionary<string, string> Of(MergedRow r, bool? systemVolume)
    {
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) facts[key] = value.Trim(); }
        // The edition is on its own: not every source knows it, and one Windows 11 would be several bars in a chart.
        var os = OsNames.Read(r.OsName);
        Add(ExploreFields.Os, os?.Short);
        Add(ExploreFields.OsVersion, os is null ? r.OsVersion : OsNames.WithVersion(os, r.OsVersion, r.OsRelease));
        Add(ExploreFields.OsEdition, os?.Edition);
        Add(ExploreFields.OsRelease, r.OsRelease);
        Add(ExploreFields.OsBuild, r.OsVersion);
        Add(ExploreFields.Manufacturer, r.Manufacturer);
        Add(ExploreFields.Model, r.Model);
        Add(ExploreFields.ModelNumber, r.ModelNumber);
        Add(ExploreFields.Encryption, SecurityFacts.EncryptionState(r.Bitlocker, r.IsEncrypted, systemVolume));
        Add(ExploreFields.EncryptionMethod, SecurityFacts.EncryptionMethod(r.Bitlocker, systemVolume));
        Add(ExploreFields.Tpm, SecurityFacts.Tpm(r.Tpm));
        Add(ExploreFields.SecureBoot, SecurityFacts.SecureBoot(r.SecureBoot, r.OsFamily));
        Add(ExploreFields.BiosPassword, SecurityFacts.BiosPassword(r.BiosPassword));
        Add(ExploreFields.PowerOnPassword, SecurityFacts.PowerOnPassword(r.BiosPassword));
        Add(ExploreFields.Compliance, SecurityFacts.Compliance(r.ComplianceState));
        Add(ExploreFields.WarrantyEnd, r.WarrantyEnd);
        Add(ExploreFields.WarrantyStart, r.WarrantyStart);
        Add(ExploreFields.WarrantyName, r.WarrantyName);
        Add(ExploreFields.ShippedOn, r.ShippedOn);
        return facts;
    }
}
