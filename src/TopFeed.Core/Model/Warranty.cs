using System.Globalization;

namespace TopFeed.Core.Model;

/// <summary>One service a manufacturer sold with a device: the warranty it came with, an upgrade or a contract.</summary>
/// <param name="Type">What the manufacturer calls it: Base, Upgrade, Extended, Instant or Contract; null when it does not say.</param>
public sealed record WarrantyPeriod(string? Name, string? Type, DateOnly? Start, DateOnly? End);

/// <summary>The warranty of a device as its manufacturer gives it.</summary>
/// <param name="Start">When the first of the periods began.</param>
/// <param name="End">When the last of them ends.</param>
/// <param name="Name">The service that ends last.</param>
/// <param name="Shipped">When the manufacturer delivered the device.</param>
public sealed record Warranty(DateOnly? Start, DateOnly? End, string? Name, DateOnly? Shipped, IReadOnlyList<WarrantyPeriod> Periods)
{
    /// <summary>Puts the periods together. Of several that end on the same day, the one bought on top of the basic warranty gives the name.</summary>
    public static Warranty Of(IEnumerable<WarrantyPeriod> periods, DateOnly? shipped)
    {
        var all = periods.OrderByDescending(p => p.End ?? DateOnly.MinValue).ThenBy(p => string.Equals(p.Type, "Base", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(p => p.Start ?? DateOnly.MinValue).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        return new(all.Min(p => p.Start), all.Max(p => p.End), all.FirstOrDefault(p => p.End is not null && !string.IsNullOrWhiteSpace(p.Name))?.Name, shipped, all);
    }

    /// <summary>The values as fields of the device; only those the manufacturer gave.</summary>
    public IEnumerable<(string Key, string Value)> Fields()
    {
        if (Start is { } start) yield return (FieldKeys.WarrantyStart, Text(start));
        if (End is { } end) yield return (FieldKeys.WarrantyEnd, Text(end));
        if (!string.IsNullOrWhiteSpace(Name)) yield return (FieldKeys.WarrantyName, Name.Trim());
        if (Shipped is { } shipped) yield return (FieldKeys.ShippedOn, Text(shipped));
    }

    /// <summary>"Until 2027-05-11 (Premier Support)", or "Ended on ...". Null without an end.</summary>
    public static string? Describe(string? end, string? name, DateOnly today)
    {
        if (!DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
        return (day < today ? "Ended on " : "Until ") + Text(day) + (string.IsNullOrWhiteSpace(name) ? "" : $" ({name.Trim()})");
    }

    private static string Text(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
