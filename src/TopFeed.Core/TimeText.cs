using System.Globalization;

namespace TopFeed.Core;

/// <summary>Times in sentences, in the format and time zone of the pages.</summary>
public static class TimeText
{
    public static string Minute(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
