using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Model;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "drives" grid on a hardware asset, as the texts TOPdesk shows.</summary>
public sealed record DriveRow(string Drive, string? Model, string? Type, string? Size, string? Volumes, string? Used, string? Encrypted, string Source);

/// <summary>
/// Builds the grid that lists the drives of a device on its asset, from the one source that knows them best
/// (<see cref="DriveList.Choose"/>). Used space is written in steps of 5 %, so a row changes only when a step does.
/// </summary>
public static class DrivesGrid
{
    /// <summary>The columns that tell the rows apart: a row whose other values change is updated, not replaced.</summary>
    public static readonly IReadOnlyList<string> RowKey = ["drive"];

    public static IReadOnlyList<DriveRow> Rows((IReadOnlyList<Drive> Drives, SourceKind Source)? chosen) =>
        chosen is not { } c ? [] : c.Drives.Select(d => new DriveRow(d.Name, d.Model, d.Type, SizeText(d.SizeGb),
            d.Volumes is { Count: > 0 } v ? string.Join(", ", v.Select(x => x.Name)) : null,
            d.UsedStep is { } used ? $"{used} %" : null, d.Encryption, SourcesGridBuilder.DisplayName(c.Source))).ToList();

    public static string? SizeText(long? gb) => gb is { } n ? n.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', '\'') + " GB" : null;

    public static IReadOnlyDictionary<string, string?> ToTopdesk(DriveRow r) => new Dictionary<string, string?>
    {
        ["drive"] = r.Drive, ["model"] = r.Model, ["type"] = r.Type, ["size"] = r.Size, ["volumes"] = r.Volumes, ["used"] = r.Used,
        ["encrypted"] = r.Encrypted, ["source"] = r.Source,
    };

    public static string Hash(string gridFieldId, IReadOnlyList<DriveRow> rows)
    {
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Drive, r.Model, r.Type, r.Size, r.Volumes, r.Used, r.Encrypted, r.Source)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
