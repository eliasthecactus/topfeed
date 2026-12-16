using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Software;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "installed software" grid on a hardware asset.</summary>
/// <param name="MissingSince">Set while the reports no longer list the software and it waits to be removed.</param>
public sealed record InstalledSoftwareRow(string Product, string Version, string? Publisher, string Source, DateTimeOffset? MissingSince = null);

/// <summary>
/// Builds the grid that lists the software of a device on its asset. Like the sources grid it leaves out the dates
/// (last seen changes with every report), so the grid is written only when a title, a version or its
/// status (installed, or no longer reported) changes.
/// </summary>
public static class InstalledSoftwareGrid
{
    public static IReadOnlyList<InstalledSoftwareRow> Order(IEnumerable<InstalledSoftwareRow> rows) =>
        rows.OrderBy(r => r.Product, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Product, StringComparer.Ordinal)
            .ThenBy(r => r.Version, StringComparer.Ordinal).ToList();

    /// <summary>The columns that tell the rows apart: a new version updates the row of that title.</summary>
    public static readonly IReadOnlyList<string> RowKey = ["product", "source"];

    public static IReadOnlyDictionary<string, string?> ToTopdesk(InstalledSoftwareRow r) => new Dictionary<string, string?>
    {
        ["product"] = r.Product, ["version"] = r.Version, ["publisher"] = r.Publisher, ["source"] = r.Source,
        ["status"] = InstallStatus.Text(r.MissingSince),
    };

    public static string Hash(string gridFieldId, IReadOnlyList<InstalledSoftwareRow> rows)
    {
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Product, r.Version, r.Publisher, r.Source)
            + (r.MissingSince is null ? "" : "\u001f" + InstallStatus.Text(r.MissingSince))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
