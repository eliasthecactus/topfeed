using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Explore;

/// <summary>
/// Builds an <see cref="ExploreSnapshot"/> from TopFeed's copy of TOPdesk: the assets of the mapped templates with all
/// their TOPdesk fields as last read (dropdowns as option names), and the software TopFeed lists on them in TOPdesk.
/// </summary>
public static class ExploreLoader
{
    /// <param name="topdeskFields">Names and types of TOPdesk fields by field ID, from the templates (may be empty).</param>
    /// <param name="sourceName">Display name of a source kind ("PushAgent" → "Push agent").</param>
    public static async Task<ExploreSnapshot> LoadAsync(TopFeedDbContext db, TopdeskMappingConfig mapping,
        IReadOnlyDictionary<string, (string Name, string Type)> topdeskFields, Func<string, string> sourceName, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null)
            .Select(d => new { d.Id, d.TopdeskAssetId, d.TopdeskName, d.TemplateKey, d.TopdeskStatus, d.TopdeskArchived, d.TopdeskFieldsJson, d.LastSeenAt, d.ActivityState, d.TopdeskReadAt })
            .ToListAsync(ct);
        var options = (await db.TopdeskOptions.AsNoTracking().Select(o => new { o.FieldId, o.OptionId, o.Name }).ToListAsync(ct))
            .GroupBy(o => o.FieldId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.GroupBy(o => o.OptionId, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var sources = (await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted)
                .Select(r => new { DeviceId = r.DeviceId!.Value, r.Source }).Distinct().ToListAsync(ct))
            .ToLookup(r => r.DeviceId, r => sourceName(r.Source));
        var installs = (await (from s in db.DeviceSoftware.AsNoTracking()
                               join v in db.SoftwareVersions.AsNoTracking() on s.VersionId equals v.Id
                               join p in db.SoftwareProducts.AsNoTracking() on v.ProductId equals p.Id
                               where !p.Excluded
                               select new { s.DeviceId, s.VersionId, p.DisplayName, v.Version, p.Publisher, s.Source, s.LastSeenAt, s.MissingSince }).ToListAsync(ct))
            .ToLookup(i => i.DeviceId, i => new ExploreInstall(i.DisplayName, i.Version, i.Publisher, sourceName(i.Source), i.LastSeenAt, i.MissingSince, i.VersionId));

        // Only the drives out of the records, which hold much more.
        var drives = (await db.Database.SqlQuery<DriveRecord>($"""
                select device_id, source, record_id, last_seen_at, (normalized_json -> 'drives')::text as drives_json
                from source_records where device_id is not null and not is_deleted and superseded_by is null and normalized_json -> 'drives' is not null
                """).ToListAsync(ct))
            .ToLookup(r => r.DeviceId, r => (Record: new SourceRecord { Source = Enum.Parse<SourceKind>(r.Source), RecordId = r.RecordId, Drives = Json.TryRead<List<Drive>>(r.DrivesJson) }, r.LastSeenAt));

        // Accounts and access: only from the push agent, the newest record of a device counting.
        var access = (await db.Database.SqlQuery<AccessRecord>($"""
                select device_id, last_seen_at, (normalized_json -> 'access')::text as access_json
                from source_records where device_id is not null and not is_deleted and superseded_by is null and source = 'PushAgent'
                  and jsonb_typeof(normalized_json -> 'access') = 'object'
                """).ToListAsync(ct))
            .GroupBy(r => r.DeviceId).ToDictionary(g => g.Key, g => AccessValues(Json.TryRead<AccessReport>(g.OrderByDescending(r => r.LastSeenAt).First().AccessJson)));

        // The TOPdesk fields: every field the assets have a value for, named as in TOPdesk (else as in the mapping).
        // Not the card keys: whoever has one sees the card without signing in, and these values go to Excel and Power BI too.
        var hidden = mapping.CardKeyFields;
        var parsed = rows.Select(r => (Row: r, Fields: Without(Parse(r.TopdeskFieldsJson), hidden))).ToList();
        var mapped = mapping.HardwareTemplates.SelectMany(t => t.Fields).GroupBy(f => f.TopdeskFieldId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().FieldKey, StringComparer.OrdinalIgnoreCase);
        var fieldIds = parsed.SelectMany(p => p.Fields.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var kinds = new Dictionary<string, ExploreKind>(StringComparer.OrdinalIgnoreCase);
        var fields = new List<ExploreField>(ExploreFields.BuiltIn);
        foreach (var id in fieldIds)
        {
            var known = topdeskFields.TryGetValue(id, out var meta);
            var kind = known && meta.Type.Length > 0 ? KindOf(meta.Type) : Infer(parsed.Select(p => p.Fields.GetValueOrDefault(id)));
            kinds[id] = kind;
            var name = known && meta.Name.Length > 0 ? meta.Name : mapped.TryGetValue(id, out var key) ? $"{key} ({id})" : id;
            fields.Add(new ExploreField(ExploreFields.TopdeskPrefix + id, name, ExploreScope.Device, kind, "TOPdesk fields",
                topdeskFields.Count == 0 ? null : known && meta.Type.Length > 0 ? kind : ExploreKind.Text));
        }
        // Two TOPdesk fields with the same name are told apart by their ID.
        foreach (var same in fields.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1)).ToList())
            fields[fields.IndexOf(same)] = same with { Name = $"{same.Name} ({same.Key[ExploreFields.TopdeskPrefix.Length..]})" };

        var devices = parsed.Select(p =>
        {
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var dates = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, raw) in p.Fields)
            {
                var v = raw;
                if (v is not null && options.TryGetValue(id, out var names) && names.TryGetValue(v, out var optionName)) v = optionName;
                v = kinds.GetValueOrDefault(id) switch
                {
                    ExploreKind.Bool when v is not null => v.Trim().ToLowerInvariant() is "true" or "1" or "yes" ? "yes" : v.Trim().ToLowerInvariant() is "false" or "0" or "no" ? "no" : v,
                    ExploreKind.Date when v is not null && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) => ExploreEngine.FormatDate(at),
                    _ => v,
                };
                values[id] = v;
                if (kinds.GetValueOrDefault(id) == ExploreKind.Date && Reporting.ReportValue.Time(raw) is { } date) dates[id] = date;
            }
            return new ExploreDevice
            {
                Id = p.Row.Id, AssetId = p.Row.TopdeskAssetId, Name = p.Row.TopdeskName,
                Template = mapping.Template(p.Row.TemplateKey)?.Name ?? p.Row.TemplateKey,
                Status = p.Row.TopdeskStatus, Archived = p.Row.TopdeskArchived, Fields = values, Dates = dates,
                LastSeen = p.Row.LastSeenAt, Activity = p.Row.ActivityState,
                Sources = sources[p.Row.Id].Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Drives = DriveList.Choose(drives[p.Row.Id])?.Drives ?? [],
                Access = access.GetValueOrDefault(p.Row.Id) ?? new Dictionary<string, string>(),
                Installs = installs[p.Row.Id].OrderBy(i => i.Product, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }).ToList();
        return new ExploreSnapshot
        {
            Devices = devices, Fields = fields, LoadedAt = now,
            TopdeskReadAt = rows.Select(r => r.TopdeskReadAt).Max(),
        };
    }

    private sealed record DriveRecord(Guid DeviceId, string Source, string RecordId, DateTimeOffset? LastSeenAt, string? DrivesJson);
    private sealed record AccessRecord(Guid DeviceId, DateTimeOffset? LastSeenAt, string? AccessJson);

    /// <summary>The values Explore shows of an access report: true and false as yes and no, like the TOPdesk checkboxes.</summary>
    private static Dictionary<string, string> AccessValues(AccessReport? report)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (report is null) return values;
        foreach (var (key, value) in report.Fields()) values[key] = value switch { "true" => "yes", "false" => "no", _ => value };
        if (report.Accounts.Count > 0) values[ExploreFields.AccessAccountNames] = string.Join(", ", report.Accounts.Select(a => a.Name).Order(StringComparer.OrdinalIgnoreCase));
        return values;
    }

    private static Dictionary<string, string?> Without(Dictionary<string, string?> values, IReadOnlySet<string> hidden)
    {
        foreach (var id in hidden) values.Remove(id);
        return values;
    }

    private static Dictionary<string, string?> Parse(string json)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return values;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                values[p.Name] = p.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Object when p.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String => n.GetString(),
                    JsonValueKind.Object when p.Value.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String => i.GetString(),
                    _ => p.Value.GetRawText(),
                };
            }
        }
        catch (JsonException) { }
        return values;
    }

    private static ExploreKind KindOf(string type)
    {
        var t = type.ToLowerInvariant();
        if (t.Contains("bool") || t.Contains("check")) return ExploreKind.Bool;
        if (t.Contains("date") || t.Contains("time")) return ExploreKind.Date;
        if (t.Contains("number") || t.Contains("numeric") || t.Contains("integer") || t.Contains("decimal")) return ExploreKind.Number;
        return ExploreKind.Text;
    }

    /// <summary>Without a type from TOPdesk: yes/no when all values are true or false, a number when all are numbers.</summary>
    private static ExploreKind Infer(IEnumerable<string?> values)
    {
        var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Take(500).ToList();
        if (list.Count == 0) return ExploreKind.Text;
        if (list.All(v => v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase))) return ExploreKind.Bool;
        if (list.All(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _))) return ExploreKind.Number;
        return ExploreKind.Text;
    }
}
