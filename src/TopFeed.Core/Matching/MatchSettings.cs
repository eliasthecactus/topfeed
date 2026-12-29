using System.Text.RegularExpressions;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Matching;

/// <summary>Matching configuration (editable in the admin UI, "Rules" page).</summary>
public sealed record MatchSettings
{
    public IReadOnlySet<string> SerialBlocklist { get; init; } = SerialNormalizer.DefaultBlocklist;
    public IReadOnlySet<string> MacOuiBlocklist { get; init; } = MacAddressNormalizer.DefaultOuiBlocklist;
    public IReadOnlyList<Regex> HostnameBlocklist { get; init; } = HostnameNormalizer.DefaultBlocklist;

    /// <summary>A MAC must have been on its device at least this long before it can link other records.</summary>
    public TimeSpan MacStabilityPeriod { get; init; } = TimeSpan.FromDays(14);

    public HostnameScoring Hostname { get; init; } = new();

    /// <summary>Names for the model numbers of Lenovo, so that the number one source reports and the name of another one are the same model.</summary>
    public ModelNameBook ModelNames { get; init; } = ModelNameBook.Empty;
}

public sealed record HostnameScoring
{
    public int MatchThreshold { get; init; } = 40;
    public int WeakLinkThreshold { get; init; } = 0;
    public int RequiredLead { get; init; } = 20;

    public int DomainOu { get; init; } = 15;
    public int ModelMax { get; init; } = 15;
    public int ModelMin { get; init; } = 5;
    public int HardwareFingerprint { get; init; } = 10;
    public int OsBuild { get; init; } = 5;
    public int User { get; init; } = 10;
    public int SameIp { get; init; } = 10;
    /// <summary>A VM whose network interface (as Azure or vCenter assigned it) another source reports for the device. Enough with the name.</summary>
    public int SameVmMac { get; init; } = 40;
    public int TemporalContinuity { get; init; } = 15;
    public int ModelMismatchPenalty { get; init; } = -15;
    public int HardwareMismatchPenalty { get; init; } = -10;

    public TimeSpan ContinuityWindow { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan HandoverGap { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan IpWindow { get; init; } = TimeSpan.FromHours(1);

    /// <summary>IP ranges (CIDR) where IP equality proves nothing (VPN pools, NAT).</summary>
    public IReadOnlyList<string> IgnoredIpRanges { get; init; } = [];
}
