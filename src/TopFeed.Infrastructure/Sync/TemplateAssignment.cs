using TopFeed.Core.Classification;
using TopFeed.Core.Merging;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record TemplatePreviewRow(Guid DeviceId, string Name, string Current, string Suggested, string Reason);

/// <summary>What template routing does to the current data, before it is saved.</summary>
/// <param name="WrongTemplate">Assets in another template than a flagging rule says: they raise "Wrong template".</param>
/// <param name="Elsewhere">Assets in another template than a rule says that does not flag: only new assets go by it.</param>
public sealed record TemplatePreview(int Devices, int MatchedByRule, IReadOnlyList<TemplatePreviewRow> WrongTemplate, int Elsewhere,
    IReadOnlyDictionary<string, int> UnknownBySuggestion);

/// <summary>Template assignment for devices that exist in TOPdesk.</summary>
public static class TemplateAssignment
{
    /// <summary>
    /// The value of a machine that is not in TOPdesk, from one of its records. The family of the operating system comes
    /// from its name when the source names none, as in the merge: a rule then holds before and after the asset exists.
    /// </summary>
    public static string? ValueOf(Core.Model.SourceRecord r, string field) => field switch
    {
        Core.Model.FieldKeys.Manufacturer => r.Ids.Manufacturer ?? r.Field(field),
        Core.Model.FieldKeys.OsFamily => r.Field(field) ?? Core.Normalization.OsNormalizer.FamilyName(r.Field(Core.Model.FieldKeys.OsName)),
        _ => r.Field(field),
    };

    /// <summary>The template the rules put a merged device in. <paramref name="sources"/> are the sources that report it.</summary>
    public static TemplateChoice ForDevice(TopdeskMappingConfig mapping, MergedDevice merged, IReadOnlyList<string> sources, Classification? cls = null)
    {
        cls ??= DeviceClassifier.Classify(merged);
        IReadOnlyList<string> Values(string key) => key == RuleFields.Source ? sources : merged.Get(key) is { } v ? [v] : [];
        return mapping.Choose(Values, cls);
    }

    /// <summary>
    /// Runs <paramref name="mapping"/>'s rules on the devices and unknown devices in the database. Only for the
    /// "Try the rules" button: nothing is stored.
    /// </summary>
    public static async Task<TemplatePreview> PreviewAsync(TopFeedDbContext db, TopdeskMappingConfig mapping, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Where(d => !d.TopdeskArchived && d.TemplateKey != null)
            .Select(d => new { d.Id, d.TopdeskName, d.TemplateKey, d.MergedJson }).ToListAsync(ct);
        var sources = (await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.SupersededBy == null)
                .Select(r => new { r.DeviceId, r.Source }).Distinct().ToListAsync(ct))
            .GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.Source).ToList());

        var wrong = new List<TemplatePreviewRow>();
        var byRule = 0;
        var elsewhere = 0;
        foreach (var d in devices)
        {
            var merged = new MergedDevice(Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [], null);
            var choice = ForDevice(mapping, merged, sources.GetValueOrDefault(d.Id) ?? []);
            if (!choice.ByRule || choice.Template is null) continue;
            byRule++;
            if (choice.Template.Key == d.TemplateKey) continue;
            if (choice.Flag) wrong.Add(new(d.Id, d.TopdeskName, mapping.Template(d.TemplateKey)?.Name ?? "-", choice.Template.Name, choice.Reason));
            else elsewhere++;
        }

        // Unknown devices: the suggestion is computed in the matching step, so it is redone here with the records.
        var clusters = await db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).Select(c => c.Id).ToListAsync(ct);
        var records = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId != null && clusters.Contains(r.ClusterId.Value) && !r.IsDeleted)
            .Select(r => new { r.ClusterId, r.NormalizedJson }).ToListAsync(ct);
        var unknown = new Dictionary<string, int>();
        foreach (var g in records.GroupBy(r => r.ClusterId!.Value))
        {
            var recs = g.Select(r => Json.Read<Core.Model.SourceRecord>(r.NormalizedJson))
                .OrderBy(r => r.Source switch
                {
                    Core.Model.SourceKind.PushAgent => 0, Core.Model.SourceKind.VCenter or Core.Model.SourceKind.Azure => 1,
                    Core.Model.SourceKind.Intune => 2, Core.Model.SourceKind.CrowdStrike or Core.Model.SourceKind.SentinelOne => 3, _ => 9,
                }).ToList();
            var cls = DeviceClassifier.Classify(recs[0]);
            IReadOnlyList<string> Values(string field) => field == RuleFields.Source
                ? recs.Select(r => r.Source.ToString()).Distinct().ToList()
                : recs.Select(r => ValueOf(r, field))
                    .OfType<string>().Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var name = mapping.Choose(Values, cls).Template?.Name ?? "-";
            unknown[name] = unknown.GetValueOrDefault(name) + 1;
        }
        return new(devices.Count, byRule, wrong.OrderBy(w => w.Name).ToList(), elsewhere, unknown);
    }
}
