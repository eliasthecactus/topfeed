using System.Text.RegularExpressions;

namespace TopFeed.Host.Components.Shared;

/// <summary>Display helpers. Times are shown in server local time.</summary>
public static partial class Fmt
{
    public static string Time(DateTimeOffset? t) => t is null ? "-" : t.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    public static string Date(DateTimeOffset? t) => t is null ? "-" : t.Value.ToLocalTime().ToString("yyyy-MM-dd");

    public static string Ago(DateTimeOffset? t)
    {
        if (t is null) return "never";
        var d = DateTimeOffset.UtcNow - t.Value;
        if (d < TimeSpan.Zero) return "just now";
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        return $"{(int)d.TotalDays} d ago";
    }

    /// <summary>Integer with apostrophe thousands separator (1'234).</summary>
    public static string Number(long n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(",", "'");

    public static string Short(string? s, int max = 80) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";

    /// <summary>Masks protected secrets in audit values (spec 17: secrets masked).</summary>
    public static string? MaskSecrets(string? s) => s is null ? null : SecretJson().Replace(s, "\"$1\": \"***\"");

    [GeneratedRegex("\"([A-Za-z]*(?:[Pp]assword|[Ss]ecret|[Tt]oken|[Pp]rotected)[A-Za-z]*)\"\\s*:\\s*\"[^\"]*\"")]
    private static partial Regex SecretJson();

    /// <summary>Badge color for a status, health or outcome value.</summary>
    public static Microsoft.FluentUI.AspNetCore.Components.BadgeColor StatusColor(string? status) => status switch
    {
        "ok" or "Executed" or "resolved" or "Healthy" or "active" or "Linked" => Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Success,
        "partial" or "Planned" or "acknowledged" or "Degraded" or "running" or "Candidate" or "inactive" => Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Warning,
        "failed" or "Failed" or "open" or "Unhealthy" or "Conflict" => Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Danger,
        "suppressed" or "Disabled" or "orphan" => Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Subtle,
        _ => Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Informative,
    };

    public static string Duration(DateTimeOffset start, DateTimeOffset? end)
    {
        if (end is null) return "running";
        var d = end.Value - start;
        return d.TotalSeconds < 60 ? $"{d.TotalSeconds:0} s" : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{(int)d.TotalHours} h {d.Minutes} min";
    }

    /// <summary>Integration health derived from failures and the age of the last success.</summary>
    public static string Health(TopFeed.Infrastructure.Persistence.IntegrationEntity i, int schedulerMinutes) =>
        TopFeed.Infrastructure.Integrations.IntegrationHealth.Of(i, schedulerMinutes, DateTimeOffset.UtcNow);

    /// <summary>CSV field escaping (also neutralizes spreadsheet formulas).</summary>
    public static string Csv(string? v)
    {
        v ??= "";
        if (v.Length > 0 && "=+-@".Contains(v[0])) v = "'" + v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }
}
