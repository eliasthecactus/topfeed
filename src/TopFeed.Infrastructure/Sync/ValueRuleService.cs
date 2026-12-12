using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

public sealed record ValuePreviewRow(string Source, string? Hostname, string RuleName, string Field, string? Before, string? After);

public sealed record ValuePreview(int RecordsChecked, int RecordsChanged, IReadOnlyList<int> ChangedPerRule, IReadOnlyList<ValuePreviewRow> Samples);

/// <summary>A custom value that records carry, with the number of records.</summary>
public sealed record CustomKeyUse(string Key, int Records);

/// <summary>Applies value rules to stored records: after a change of the rules, and for the preview.</summary>
public static class ValueRuleService
{
    private const int BatchSize = 1000;
    public const int PreviewRecords = 5000;
    private const int PreviewSamples = 300;

    public static async Task<IReadOnlyList<ValueRule>> LoadRulesAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKeys.Fields).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return Json.TryRead<FieldsConfig>(json)?.ValueRules ?? [];
    }

    /// <summary>The record as the source sent it.</summary>
    /// <param name="softwareJson">Its stored software report, for who needs the whole record (the content hash covers the report).</param>
    public static SourceRecord Original(SourceRecordEntity e, string? softwareJson = null)
    {
        var r = SourceRecordJson.Read(e.NormalizedJson, softwareJson);
        return Json.TryRead<Dictionary<string, FieldValue>>(e.RawFieldsJson) is { } raw ? r with { Fields = raw } : r;
    }

    /// <summary>
    /// Applies the rules again to every stored record, starting from the values the sources sent. Changed records mark
    /// their device for merging; a change of the model or OS also sends the record through matching again.
    /// </summary>
    public static async Task<int> ReapplyAsync(TopFeedDbContext db, IReadOnlyList<ValueRule> rules, DateTimeOffset now, CancellationToken ct)
    {
        var changed = 0;
        var dirty = new HashSet<Guid>();
        Guid? lastId = null;
        while (true)
        {
            var query = db.SourceRecords.Where(r => !r.IsDeleted);
            if (lastId is { } after) query = query.Where(r => r.Id > after);
            var batch = await query.OrderBy(r => r.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) break;
            lastId = batch[^1].Id;
            var software = await SourceRecordJson.SoftwareOfAsync(db, batch.Select(e => e.Id).ToList(), ct);
            foreach (var e in batch)
            {
                var original = Original(e, software.GetValueOrDefault(e.Id));
                var (result, changes) = ValueRuleEngine.Apply(rules, original);
                // Rules change fields, never the software report: its column stays as it is.
                var json = SourceRecordJson.Write(result).Normalized;
                var rawJson = changes.Count == 0 ? null : Json.Write(original.Fields);
                // jsonb does not keep key order or whitespace, so the stored text never equals the serializer's: compare content.
                if (SameJson(json, e.NormalizedJson) && SameJson(rawJson, e.RawFieldsJson)) continue;
                var hashes = RecordStore.Hashes(result);
                if (hashes.Split('|')[0] != e.ContentHash.Split('|').FirstOrDefault()) e.NeedsMatch = true;
                // A report that is still inside the record's JSON (and not in its column) moves to the column with it.
                if (original.Software is not null && !software.ContainsKey(e.Id))
                {
                    var report = db.SourceRecordSoftware.Attach(new SourceRecordSoftwareEntity { Id = e.Id });
                    report.Entity.SoftwareJson = SourceRecordJson.Write(result).Software;
                    report.Property(x => x.SoftwareJson).IsModified = true;
                }
                e.NormalizedJson = json;
                e.RawFieldsJson = rawJson;
                e.ContentHash = hashes;
                e.Manufacturer = Core.Normalization.ManufacturerNormalizer.Normalize(result.Ids.Manufacturer ?? result.Field(FieldKeys.Manufacturer));
                changed++;
                if (e.DeviceId is { } d) dirty.Add(d);
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            if (batch.Count < BatchSize) break;
        }
        if (dirty.Count > 0)
        {
            var ids = dirty.ToList();
            await DeviceDirty.MarkAsync(db, db.Devices.Where(d => ids.Contains(d.Id)), d => dirty.Contains(d.Id), "value rules changed", ct);
        }
        return changed;
    }

    /// <summary>Same JSON content: the order of object members and the whitespace do not count.</summary>
    internal static bool SameJson(string? a, string? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a == b) return true;
        try { return JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b)); }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>What the rules would do to the most recently received records. Stores nothing.</summary>
    public static async Task<ValuePreview> PreviewAsync(TopFeedDbContext db, IReadOnlyList<ValueRule> rules, CancellationToken ct)
    {
        var records = await db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted)
            .OrderByDescending(r => r.LastReceivedAt).Take(PreviewRecords).ToListAsync(ct);
        var perRule = new int[rules.Count];
        var samples = new List<ValuePreviewRow>();
        var changedRecords = 0;
        foreach (var e in records)
        {
            var original = Original(e);
            var (_, changes) = ValueRuleEngine.Apply(rules, original);
            if (changes.Count == 0) continue;
            changedRecords++;
            foreach (var i in changes.Select(c => c.RuleIndex).Distinct()) perRule[i]++;
            foreach (var c in changes)
                if (samples.Count < PreviewSamples)
                    samples.Add(new ValuePreviewRow(e.Source, original.Ids.Hostname ?? e.Hostname, c.RuleName, c.Field, c.Before, c.After));
        }
        return new ValuePreview(records.Count, changedRecords, perRule, samples);
    }

    /// <summary>Custom values that sources send (the push agent's own scripts), as sent, with the number of records each.</summary>
    public static async Task<IReadOnlyList<CustomKeyUse>> CustomKeysAsync(TopFeedDbContext db, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<CustomKeyUse>(
                """
                select substr(k, 8) as "Key", count(*)::int as "Records"
                from source_records, jsonb_object_keys(coalesce(raw_fields_json, normalized_json -> 'fields')) as k
                where not is_deleted and k like 'custom\_%'
                group by k order by k
                """).ToListAsync(ct);
}
