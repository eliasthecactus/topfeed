using System.Globalization;

namespace TopFeed.Core.Matching;

/// <summary>Plain words for what matching found, for alerts and pages.</summary>
public static class MatchText
{
    /// <summary>What a kind of evidence is, for example "Same user" for <c>user</c>.</summary>
    public static string Evidence(string attribute) => attribute switch
    {
        "serial" => "Serial number",
        "manufacturer" => "Manufacturer",
        "os_family" => "Operating system",
        "handover" => "First and last seen",
        "domain_ou" => "Same domain and OU",
        "model" => "Same model",
        "model_mismatch" => "Different model",
        "hardware" => "Same hardware",
        "hardware_mismatch" => "Different hardware",
        "os_build" => "Same OS build",
        "user" => "Same user",
        "ip" => "Same IP address",
        "vm_mac" => "Same MAC address",
        "temporal_continuity" => "Both recently active",
        _ when attribute.StartsWith("anchor:", StringComparison.Ordinal) => Id(attribute),
        _ => attribute,
    };

    /// <summary>Why an asset with the same name is ruled out, as the end of "The name matches, but ...".</summary>
    public static string RuledOut(string veto) => veto switch
    {
        "serial" => "the asset has another serial number",
        "manufacturer" => "the manufacturer is different",
        "os_family" => "the operating system is different",
        "handover" => "the asset was last seen long before this record first appeared",
        _ when veto.StartsWith("anchor:", StringComparison.Ordinal) => $"the asset has another {Id(veto)}",
        _ => veto,
    };

    /// <summary>All rules that exclude the asset of <paramref name="scores"/>, as <see cref="RuledOut(string)"/> words them. Null when none does.</summary>
    public static string? RuledOut(IEnumerable<CandidateScore> scores)
    {
        var why = scores.SelectMany(c => c.Evidence.Where(e => e.IsVeto).Select(e => e.Attribute).Prepend(c.Veto)).OfType<string>().Distinct().Select(RuledOut).ToList();
        return why.Count == 0 ? null : string.Join(", ", why);
    }

    /// <summary>What a rule that excludes an asset can also mean, for someone who decides whether it is the same machine after all.</summary>
    public static string? RuledOutHint(string veto) => veto switch
    {
        "serial" => "Usually another machine with the same name.",
        "handover" => "Also the case for the same machine when it was switched off for a while before TopFeed first read the record.",
        _ when veto.StartsWith("anchor:", StringComparison.Ordinal) => "Also the case for the same machine after it was installed or joined again.",
        _ => null,
    };

    /// <summary>The two values a rule compared: "Record ABC, asset DEF".</summary>
    public static string Compared(Evidence e) => e.Attribute == "handover"
        ? $"Record first read {Value(e.RecordValue)}, asset last seen {Value(e.DeviceValue)}"
        : $"{char.ToUpperInvariant(Evidence(e.Attribute)[0])}{Evidence(e.Attribute)[1..]}: record {Value(e.RecordValue)}, asset {Value(e.DeviceValue)}";

    /// <summary>A compared value; times in the format of the pages.</summary>
    public static string Value(string? value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? TimeText.Minute(at) : value ?? "-";

    /// <summary>The result of matching in sentences, with the assets that came into question.</summary>
    public static string Describe(string? reason, IReadOnlyList<CandidateScore> candidates, IReadOnlyList<Guid> conflicting, IReadOnlyList<string> hints, Func<Guid, string> name)
    {
        var parts = new List<string> { Sentence(string.IsNullOrWhiteSpace(reason) ? "Needs a decision" : reason) };
        if (conflicting.Count > 0) parts.Add($"Points to: {string.Join(", ", conflicting.Select(name))}.");
        foreach (var c in candidates.Take(3))
        {
            var points = Points(c);
            parts.Add($"Possible asset: {name(c.DeviceId)} ({(c.Veto is { } v ? RuledOut(v) : $"score {c.Score}")}{(points.Length > 0 ? ": " + points : "")}).");
        }
        parts.AddRange(hints.Select(Sentence));
        parts.Add("Decide on the Devices page, tab \"Needs a decision\".");
        return string.Join(" ", parts);
    }

    /// <summary>What the score of an asset is made of: "both recently active +15, same IP address -20". Empty without points.</summary>
    public static string Points(CandidateScore c) => string.Join(", ",
        c.Evidence.Where(e => e.Points != 0).Select(e => $"{Lower(Evidence(e.Attribute))} {e.Points.ToString("+0;-0", CultureInfo.InvariantCulture)}"));

    private static string Lower(string s) => char.ToLowerInvariant(s[0]) + s[1..];

    private static string Sentence(string s)
    {
        s = s.Trim();
        return char.ToUpperInvariant(s[0]) + s[1..] + (s[^1] is '.' or '!' or '?' ? "" : ".");
    }

    private static string Id(string anchor) => anchor["anchor:".Length..] switch
    {
        nameof(AnchorType.DirectoryId) => "directory ID",
        nameof(AnchorType.IntuneDeviceId) => "Intune ID",
        nameof(AnchorType.FalconAid) => "CrowdStrike ID",
        nameof(AnchorType.SentinelOneId) => "SentinelOne ID",
        nameof(AnchorType.SplashtopId) => "Splashtop ID",
        nameof(AnchorType.VCenterInstanceUuid) => "vCenter ID",
        nameof(AnchorType.SmbiosUuid) => "hardware UUID",
        nameof(AnchorType.AgentId) => "agent ID",
        var other => other,
    };
}
