namespace TopFeed.Core.Software;

/// <summary>
/// What the lists say about an installation: installed, or in the grace period because the newest reports of its source
/// no longer list it. It is removed once two reports in a row missed it and seven days have passed.
/// </summary>
public static class InstallStatus
{
    public const int GraceDays = 7;
    public const int GraceReports = 2;
    public const string Installed = "Installed";

    public static string Text(DateTimeOffset? missingSince) =>
        missingSince is { } t ? $"Not reported since {t.UtcDateTime:yyyy-MM-dd}" : Installed;

    /// <summary>True when the installation has been missing often and long enough to be removed.</summary>
    public static bool IsOver(DateTimeOffset missingSince, int missingCount, DateTimeOffset now) =>
        missingCount >= GraceReports && now - missingSince >= TimeSpan.FromDays(GraceDays);
}
