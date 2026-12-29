using System.Globalization;
using System.Text.RegularExpressions;

namespace TopFeed.Infrastructure.Explore;

/// <summary>A column of the result.</summary>
public sealed record ExploreColumn(string Key, string Name, ExploreKind Kind);

/// <summary>
/// One row: the values of the columns, the device it is about (none for a Software row) and the installation (none for a
/// Devices row).
/// </summary>
public sealed record ExploreRow(Guid? DeviceId, IReadOnlyList<string> Cells, ExploreInstall? Install = null);

/// <summary>One group: its values (one per grouped field) and the number of distinct devices in it.</summary>
public sealed record ExploreGroup(IReadOnlyList<string> Keys, int Devices);

public sealed record ExploreResult(
    IReadOnlyList<ExploreColumn> Columns,
    IReadOnlyList<ExploreRow> Rows,
    /// <summary>Distinct devices in the result.</summary>
    int Devices,
    IReadOnlyList<ExploreColumn> GroupColumns,
    IReadOnlyList<ExploreGroup> Groups,
    /// <summary>With two grouped fields: the groups of the first alone (distinct devices, not the sum of its parts).</summary>
    IReadOnlyList<ExploreGroup> Totals,
    IReadOnlyList<string> Problems);

/// <summary>
/// Runs an <see cref="ExploreQuery"/> on an <see cref="ExploreSnapshot"/>. Filters on asset fields pick devices; filters
/// on software fields (product, version, ...) pick installations, and a device takes part when one of its installations
/// passes all of them together ("7-Zip below 24.0" is one installation, not 7-Zip and some other old version).
/// </summary>
public static partial class ExploreEngine
{
    public const string EmptyValue = "(empty)";
    private const int ListLimit = 20;

    /// <summary>The value as text: dates as "yyyy-MM-dd HH:mm" (local time), so they sort as text too.</summary>
    public static Func<DateTimeOffset, string> FormatDate { get; set; } = d => d.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A row before it becomes cells: a device with installations, or (Software view) a product version with its devices.</summary>
    private sealed record Item(ExploreDevice? Device, IReadOnlyList<ExploreInstall> Installs, ExploreInstall? Version, IReadOnlyList<ExploreDevice> Devices);

    public static ExploreResult Run(ExploreSnapshot data, ExploreQuery q, DateTimeOffset now)
    {
        var problems = new List<string>();
        var filters = new List<(ExploreFilter Filter, ExploreField Field)>();
        foreach (var f in q.Filters)
        {
            if (data.FieldsByKey.TryGetValue(f.Field, out var field)) filters.Add((f, field));
            else problems.Add($"The field \"{f.Field}\" is no longer known; its filter is left out.");
        }
        var items = Items(data, q.View, filters, now);

        var columns = Columns(data, q, filters).ToList();
        var rows = new List<(Item Item, string[] Cells)>(items.Count);
        foreach (var item in items) rows.Add((item, columns.Select(c => Cell(item, c.Key)).ToArray()));
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var s = q.Search.Trim();
            rows = rows.Where(r => r.Cells.Any(c => c.Contains(s, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        var sortAt = q.Sort is null ? 0 : columns.FindIndex(c => string.Equals(c.Key, q.Sort, StringComparison.OrdinalIgnoreCase));
        if (sortAt < 0) sortAt = 0;
        var comparer = Comparer<string>.Create(NaturalCompare);
        rows = (q.Descending ? rows.OrderByDescending(r => r.Cells[sortAt], comparer) : rows.OrderBy(r => r.Cells[sortAt], comparer))
            .ThenBy(r => r.Cells[0], comparer).ToList();

        var groupColumns = new List<ExploreColumn>();
        foreach (var key in q.GroupBy.Take(2))
            if (data.FieldsByKey.TryGetValue(key, out var gf)) groupColumns.Add(new ExploreColumn(gf.Key, gf.Name, gf.Kind));
        var groups = Groups(rows.Select(r => r.Item), groupColumns);
        var totals = groupColumns.Count > 1 ? Groups(rows.Select(r => r.Item), groupColumns.Take(1).ToList()) : groups;

        var devices = rows.SelectMany(r => r.Item.Device is { } d ? [d.Id] : r.Item.Devices.Select(x => x.Id)).Distinct().Count();
        return new ExploreResult(columns, rows.Select(r => new ExploreRow(r.Item.Device?.Id, r.Cells, r.Item.Version)).ToList(), devices, groupColumns, groups, totals, problems);
    }

    /// <summary>
    /// The values a field takes among the rows that pass the other filters, most frequent first, for suggestions while
    /// a filter is written: after "Product is 7-Zip", the versions of 7-Zip.
    /// </summary>
    public static IReadOnlyList<(string Value, int Count)> Suggestions(ExploreSnapshot data, ExploreQuery q, string fieldKey, int? skipFilter, DateTimeOffset now, int max = 60)
    {
        if (!data.FieldsByKey.TryGetValue(fieldKey, out var field)) return [];
        var others = q.Filters.Where((_, i) => i != skipFilter)
            .Where(f => data.FieldsByKey.ContainsKey(f.Field)).Select(f => (f, data.FieldsByKey[f.Field])).ToList();
        var view = field.Scope == ExploreScope.Software || field.Kind == ExploreKind.SoftwareList ? ExploreView.Installations : ExploreView.Devices;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items(data, view, others, now))
        {
            var values = field.Kind == ExploreKind.SoftwareList ? item.Installs.Select(i => i.Product) : Values(item, fieldKey);
            foreach (var v in values.Where(v => v != EmptyValue).Distinct(StringComparer.OrdinalIgnoreCase))
                counts[v] = counts.GetValueOrDefault(v) + 1;
        }
        return counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, Comparer<string>.Create(NaturalCompare))
            .Take(max).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private static List<Item> Items(ExploreSnapshot data, ExploreView view, List<(ExploreFilter Filter, ExploreField Field)> filters, DateTimeOffset now)
    {
        var deviceFilters = filters.Where(f => f.Field.Scope == ExploreScope.Device).ToList();
        var softwareFilters = filters.Where(f => f.Field.Scope == ExploreScope.Software).ToList();
        var items = new List<Item>();
        var versions = new Dictionary<(string, string, string), (ExploreInstall Install, List<ExploreDevice> Devices)>();
        foreach (var d in data.Devices)
        {
            if (!deviceFilters.All(f => Matches(DeviceValue(d, f.Field.Key), d, f.Filter, f.Field, now))) continue;
            var installs = softwareFilters.Count == 0 ? d.Installs
                : d.Installs.Where(i => softwareFilters.All(f => Matches(InstallValue(i, f.Field.Key), d, f.Filter, f.Field, now))).ToList();
            switch (view)
            {
                case ExploreView.Devices:
                    if (softwareFilters.Count == 0 || installs.Count > 0) items.Add(new Item(d, installs, null, []));
                    break;
                case ExploreView.Installations:
                    foreach (var i in installs) items.Add(new Item(d, [i], i, []));
                    break;
                case ExploreView.Software:
                    foreach (var i in installs)
                    {
                        var key = (i.Product.ToLowerInvariant(), i.Version, (i.Publisher ?? "").ToLowerInvariant());
                        if (!versions.TryGetValue(key, out var v)) versions[key] = v = (i, []);
                        if (v.Devices.Count == 0 || v.Devices[^1] != d) v.Devices.Add(d);
                    }
                    break;
            }
        }
        if (view == ExploreView.Software)
            items.AddRange(versions.Values.Select(v => new Item(null, [v.Install], v.Install, v.Devices)));
        return items;
    }

    private static IEnumerable<ExploreColumn> Columns(ExploreSnapshot data, ExploreQuery q, List<(ExploreFilter Filter, ExploreField Field)> filters)
    {
        var keys = q.View switch
        {
            ExploreView.Software => [ExploreFields.Product, ExploreFields.Version, ExploreFields.Publisher, ExploreFields.Devices],
            ExploreView.Installations => [ExploreFields.AssetId, ExploreFields.Product, ExploreFields.Version, ExploreFields.Publisher, ExploreFields.InstallState],
            _ => new List<string> { ExploreFields.AssetId, ExploreFields.Template }
                .Concat(filters.Any(f => f.Field.Scope == ExploreScope.Software) ? [ExploreFields.Product, ExploreFields.Version] : []).ToList(),
        };
        foreach (var key in keys.Concat(q.Columns).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (key == ExploreFields.Devices) yield return new ExploreColumn(key, "Devices", ExploreKind.Number);
            else if (data.FieldsByKey.TryGetValue(key, out var f)) yield return new ExploreColumn(f.Key, f.Name, f.Kind);
        }
    }

    private static string Cell(Item item, string key)
    {
        if (key == ExploreFields.Devices) return item.Devices.Count.ToString(CultureInfo.InvariantCulture);
        var values = Values(item, key).Where(v => v != EmptyValue).ToList();
        if (values.Count <= 1) return values.FirstOrDefault() ?? "";
        var shown = values.Take(ListLimit);
        return string.Join(", ", shown) + (values.Count > ListLimit ? $", … ({values.Count - ListLimit} more)" : "");
    }

    /// <summary>The distinct values of a field for a row, sorted; <see cref="EmptyValue"/> when it has none.</summary>
    private static List<string> Values(Item item, string key)
    {
        IEnumerable<string?> raw = ExploreFields.IsSoftware(key)
            ? (item.Version is { } one ? [InstallValue(one, key)] : item.Installs.Select(i => InstallValue(i, key)))
            : item.Device is { } d ? [DeviceValue(d, key)] : item.Devices.Select(x => DeviceValue(x, key));
        var values = raw.Select(v => v?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(Comparer<string>.Create(NaturalCompare)).ToList();
        return values.Count == 0 ? [EmptyValue] : values;
    }

    private static List<ExploreGroup> Groups(IEnumerable<Item> items, List<ExploreColumn> by)
    {
        if (by.Count == 0) return [];
        var groups = new Dictionary<string, (string[] Keys, HashSet<Guid> Devices)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var ids = item.Device is { } d ? [d.Id] : item.Devices.Select(x => x.Id).ToArray();
            foreach (var (a, b) in Pairs(item, by))
            {
                var keys = by.Count > 1 ? new[] { a, b } : [a];
                var k = string.Join('\u001f', keys);
                if (!groups.TryGetValue(k, out var g)) groups[k] = g = (keys, []);
                g.Devices.UnionWith(ids);
            }
        }
        return groups.Values.Select(g => new ExploreGroup(g.Keys, g.Devices.Count))
            .OrderByDescending(g => g.Devices).ThenBy(g => string.Join(' ', g.Keys), Comparer<string>.Create(NaturalCompare)).ToList();
    }

    /// <summary>
    /// The group keys of a row. Two software fields pair up per installation (product with its own version, not with
    /// the versions of the device's other products); otherwise every value of the first with every value of the second.
    /// </summary>
    private static IEnumerable<(string, string)> Pairs(Item item, List<ExploreColumn> by)
    {
        if (by.Count > 1 && ExploreFields.IsSoftware(by[0].Key) && ExploreFields.IsSoftware(by[1].Key))
            return item.Installs.Select(i => (Text(InstallValue(i, by[0].Key)), Text(InstallValue(i, by[1].Key))))
                .DefaultIfEmpty((EmptyValue, EmptyValue)).Distinct();
        var second = by.Count > 1 ? Values(item, by[1].Key) : [""];
        return Values(item, by[0].Key).SelectMany(a => second.Select(b => (a, b)));

        static string Text(string? v) => string.IsNullOrWhiteSpace(v) ? EmptyValue : v.Trim();
    }

    public static string? DeviceValue(ExploreDevice d, string key) => key switch
    {
        ExploreFields.AssetId => d.Name,
        ExploreFields.Template => d.Template,
        ExploreFields.Status => d.Status,
        ExploreFields.Archived => d.Archived ? "yes" : "no",
        ExploreFields.InstalledSoftware => string.Join(", ", d.Installs.Select(i => i.Product).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)),
        ExploreFields.SoftwareCount => d.Installs.Count.ToString(CultureInfo.InvariantCulture),
        ExploreFields.LastSeen => d.LastSeen is { } t ? FormatDate(t) : null,
        ExploreFields.Sources => string.Join(", ", d.Sources),
        ExploreFields.Activity => ExploreFields.ActivityText(d.Activity),
        ExploreFields.Drives => string.Join(", ", d.Drives.Select(x => string.Join(" ", new[] { x.Model ?? x.Name, x.Type, Core.Reconciliation.DrivesGrid.SizeText(x.SizeGb) }.Where(t => t is not null)))),
        ExploreFields.DriveCount => d.Drives.Count == 0 ? null : d.Drives.Count.ToString(CultureInfo.InvariantCulture),
        ExploreFields.FullestVolume => d.Drives.SelectMany(x => x.Volumes ?? []).Max(v => v.UsedPercent)?.ToString(CultureInfo.InvariantCulture),
        ExploreFields.SystemDriveUsed => Core.Model.DriveList.SystemVolume(d.Drives)?.UsedPercent?.ToString(CultureInfo.InvariantCulture),
        ExploreFields.DrivesEncrypted => d.Drives.Select(x => x.Encryption).OfType<string>().Distinct().ToList() switch { [] => null, [var one] => one, _ => "Partly" },
        _ when key.StartsWith(ExploreFields.AccessPrefix, StringComparison.OrdinalIgnoreCase) =>
            d.Access.GetValueOrDefault(key[ExploreFields.AccessPrefix.Length..]),
        _ when key.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase) =>
            d.Fields.GetValueOrDefault(key[ExploreFields.TopdeskPrefix.Length..]),
        _ => d.Facts.GetValueOrDefault(key),
    };

    public static string? InstallValue(ExploreInstall i, string key) => key switch
    {
        ExploreFields.Product => i.Product,
        ExploreFields.Version => i.Version,
        ExploreFields.Publisher => i.Publisher,
        ExploreFields.InstallSource => i.Source,
        ExploreFields.InstallSeen => i.LastSeen is { } t ? FormatDate(t) : null,
        ExploreFields.InstallState => i.MissingSince is null ? Core.Software.InstallStatus.Installed : "No longer reported",
        ExploreFields.InstallMissing => i.MissingSince is { } m ? FormatDate(m) : null,
        _ => null,
    };

    private static bool Matches(string? value, ExploreDevice d, ExploreFilter f, ExploreField field, DateTimeOffset now)
    {
        var values = f.Values.Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
        var v = value?.Trim() ?? "";
        // Saved views and links from before 0.16 ask for the stored word.
        if (field.Key == ExploreFields.Activity) values = values.Select(x => ExploreFields.ActivityText(x)!).ToList();
        if (field.Kind == ExploreKind.SoftwareList && f.Op is ExploreOp.Includes or ExploreOp.Excludes or ExploreOp.Is or ExploreOp.IsNot)
        {
            var has = values.Count == 0 ? d.Installs.Count > 0 : d.Installs.Any(i => values.Any(x => Like(i.Product, x)));
            return f.Op is ExploreOp.Includes or ExploreOp.Is ? has : !has;
        }
        switch (f.Op)
        {
            case ExploreOp.Empty: return v.Length == 0;
            case ExploreOp.NotEmpty: return v.Length > 0;
            case ExploreOp.Is: return values.Count == 0 || values.Any(x => Like(v, field.Kind == ExploreKind.Bool ? Bool(x) : x));
            case ExploreOp.IsNot: return !values.Any(x => Like(v, field.Kind == ExploreKind.Bool ? Bool(x) : x));
            case ExploreOp.Contains: return values.Count == 0 || values.Any(x => v.Contains(x, StringComparison.OrdinalIgnoreCase));
            case ExploreOp.NotContains: return !values.Any(x => v.Contains(x, StringComparison.OrdinalIgnoreCase));
            case ExploreOp.StartsWith: return values.Count == 0 || values.Any(x => v.StartsWith(x, StringComparison.OrdinalIgnoreCase));
            case ExploreOp.OlderThanDays or ExploreOp.WithinDays or ExploreOp.InNextDays:
            {
                // "NaN", "Infinity" or a number of days beyond any date would make the date itself fail.
                if (values.Count == 0 || !double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var days) || !double.IsFinite(days)) return true;
                days = Math.Clamp(days, -36_500, 36_500);
                var at = Date(v);
                return f.Op switch
                {
                    ExploreOp.OlderThanDays => at is null || at < now.AddDays(-days),
                    // A day without a time is its midnight: today still counts as ahead, and a clock a little fast is not the future.
                    ExploreOp.InNextDays => at is not null && at > now.AddDays(-1) && at <= now.AddDays(days),
                    _ => at is not null && at >= now.AddDays(-days) && at <= now.AddDays(1),
                };
            }
            case ExploreOp.Less or ExploreOp.LessOrEqual or ExploreOp.Greater or ExploreOp.GreaterOrEqual:
            {
                if (values.Count == 0) return true;
                if (v.Length == 0) return false;
                var c = Compare(v, values[0], field.Kind);
                return f.Op switch { ExploreOp.Less => c < 0, ExploreOp.LessOrEqual => c <= 0, ExploreOp.Greater => c > 0, _ => c >= 0 };
            }
            default: return true;
        }
    }

    private static string Bool(string x) => x.Trim().ToLowerInvariant() switch { "true" or "1" or "ja" or "yes" => "yes", "false" or "0" or "nein" or "no" => "no", var o => o };

    /// <summary>Equal, case ignored; * stands for any text ("Microsoft Visual C++*").</summary>
    private static bool Like(string value, string pattern)
    {
        if (!pattern.Contains('*')) return string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase);
        try { return Regex.IsMatch(value, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static int Compare(string a, string b, ExploreKind kind)
    {
        if (kind == ExploreKind.Date && Date(a) is { } da && Date(b) is { } db) return da.CompareTo(db);
        if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var na) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var nb)
            && kind != ExploreKind.Version)
            return na.CompareTo(nb);
        return NaturalCompare(a, b);
    }

    private static DateTimeOffset? Date(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d
        : DateTimeOffset.TryParse(s, CultureInfo.GetCultureInfo("de-CH"), DateTimeStyles.AssumeLocal, out d) ? d : null;

    /// <summary>Text with numbers compared as numbers: 9 before 10, 24.8 before 24.10, "NB-2" before "NB-10".</summary>
    public static int NaturalCompare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var si = i; while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                var sj = j; while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var x = a[si..i].TrimStart('0'); var y = b[sj..j].TrimStart('0');
                if (x.Length != y.Length) return x.Length.CompareTo(y.Length);
                var c = string.CompareOrdinal(x, y);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
