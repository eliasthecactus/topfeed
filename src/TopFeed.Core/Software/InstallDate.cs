using System.Globalization;

namespace TopFeed.Core.Software;

/// <summary>
/// The day a source gives for an installation. It is the day the product was installed or last updated: Windows Installer
/// writes a new one with every patch and repair, and so do rpm and dpkg with every version.
/// </summary>
public static class InstallDate
{
    /// <summary>Older ones are no dates of an installation but a zero in one of the usual ways to count (1601, 1970, 1980).</summary>
    private static readonly DateOnly Oldest = new(1995, 1, 1);

    /// <summary>
    /// Reads "2026-11-03" and a time such as "2026-11-03T00:00:00Z". A time counts in UTC: where a source only has the day,
    /// it writes midnight UTC, which is still the day before further west. Null for anything else, and for a day that cannot be.
    /// </summary>
    public static DateOnly? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            // Only times written the ISO way: "03/11/2026" is another day depending on who wrote it.
            if (text.Trim() is not { Length: > 10 } t || t[4] != '-' || t[7] != '-' || t[10] is not ('T' or ' ')
                || !DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return null;
            day = DateOnly.FromDateTime(time.UtcDateTime);
        }
        // A day ahead can be right: the clock of the device, or its time zone.
        return day < Oldest || day > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) ? null : day;
    }
}
