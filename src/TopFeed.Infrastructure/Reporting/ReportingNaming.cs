using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TopFeed.Infrastructure.Explore;

namespace TopFeed.Infrastructure.Reporting;

/// <summary>Names of columns and tables, and the bookkeeping that keeps them the same.</summary>
public static class ReportingNaming
{
    private const int MaxLength = 100;

    /// <summary>
    /// Adds the TOPdesk fields and saved views that are new, and drops views that no longer exist. Fields are never
    /// removed or renamed here. Returns the same object when nothing changed.
    /// </summary>
    public static ReportingConfig Reconcile(ReportingConfig config, IEnumerable<ExploreField> fields, IReadOnlyCollection<string> views, IReadOnlySet<string> reserved)
    {
        var list = config.Fields.ToList();
        var changed = false;
        foreach (var f in fields.Where(f => f.TopdeskKind is not null && f.Key.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            var id = f.Key[ExploreFields.TopdeskPrefix.Length..];
            var at = list.FindIndex(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                var taken = list.Select(x => x.Column).Concat(reserved).ToHashSet(StringComparer.OrdinalIgnoreCase);
                list.Add(new ReportingField(id, Free(Identifier(id), "topdesk_", taken), TypeOf(f.TopdeskKind!.Value), f.Name));
                changed = true;
            }
            else if (list[at].Name != f.Name || list[at].Type is null)
            {
                list[at] = list[at] with { Name = f.Name, Type = list[at].Type ?? TypeOf(f.TopdeskKind!.Value) };
                changed = true;
            }
        }

        var tables = config.Views.Where(v => views.Contains(v.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        changed |= tables.Count != config.Views.Count;
        foreach (var name in views.Where(v => !tables.ContainsKey(v)).Order(StringComparer.OrdinalIgnoreCase))
        {
            var table = "View_" + Identifier(name).TrimStart('_');
            // A name without a letter or digit of the Latin alphabet, or one that another view already has.
            if (table == "View_" || tables.Values.Contains(table, StringComparer.OrdinalIgnoreCase))
                table = table.TrimEnd('_') + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())))[..6].ToLowerInvariant();
            tables[name] = table;
            changed = true;
        }
        return changed ? config with { Fields = list, Views = tables } : config;
    }

    public static ReportType TypeOf(ExploreKind kind) => kind switch
    {
        ExploreKind.Number => ReportType.Number,
        ExploreKind.Date => ReportType.Time,
        ExploreKind.Bool => ReportType.Bool,
        _ => ReportType.Text,
    };

    /// <summary>Letters, digits and "_" only, starting with a letter or "_": "Geräte ohne Agent" → "Geraete_ohne_Agent".</summary>
    public static string Identifier(string text)
    {
        var plain = text.Trim().Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("Ä", "Ae").Replace("Ö", "Oe").Replace("Ü", "Ue").Replace("ß", "ss")
            .Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark);
        var sb = new StringBuilder();
        foreach (var c in plain)
        {
            var ok = char.IsAsciiLetterOrDigit(c) || c == '_';
            if (ok) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var name = sb.ToString().TrimEnd('_');
        if (name.Length > MaxLength) name = name[..MaxLength];
        return name.Length == 0 || char.IsAsciiDigit(name[0]) ? "_" + name : name;
    }

    private static string Free(string name, string prefix, HashSet<string> taken)
    {
        if (!taken.Contains(name) && name != "_") return name;
        name = prefix + name.TrimStart('_');
        var free = name;
        for (var n = 2; taken.Contains(free); n++) free = $"{name}_{n}";
        return free;
    }
}
