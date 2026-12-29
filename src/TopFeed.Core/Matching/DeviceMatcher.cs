using System.Net;
using TopFeed.Core.Normalization;
using TopFeed.Core.Model;

namespace TopFeed.Core.Matching;

public enum MatchOutcome
{
    /// <summary>Record linked to a device.</summary>
    Linked,
    /// <summary>Hostname-only link for attach-only sources; used for ghost detection, not for mastering.</summary>
    WeakLinked,
    /// <summary>Contradicting evidence (two devices, manufacturer mismatch, ...). Needs a human.</summary>
    Conflict,
    /// <summary>Hostname candidate found but not convincing. Goes to match_candidates.</summary>
    Candidate,
    /// <summary>Nothing found. Becomes (part of) an unknown cluster if the source may create clusters.</summary>
    Unmatched,
    /// <summary>Record is out of scope (personal device, non-persistent VDI, blocklisted).</summary>
    OutOfScope,
}

public enum MatchMethod { None, Existing, IdentityAnchor, Serial, Mac, HostnameScored, HostnameWeak, Manual, NameAndMac }

public sealed record Evidence(string Attribute, string? RecordValue, string? DeviceValue, int Points, bool IsVeto = false);

public sealed record CandidateScore(Guid DeviceId, int Score, IReadOnlyList<Evidence> Evidence, string? Veto);

public sealed record MatchResult
{
    public required MatchOutcome Outcome { get; init; }
    public Guid? DeviceId { get; init; }
    public MatchMethod Method { get; init; }
    public int Confidence { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<Guid> ConflictingDevices { get; init; } = [];
    public IReadOnlyList<CandidateScore> Candidates { get; init; } = [];
    /// <summary>Diagnostic hints (e.g. "possible hardware change of device X").</summary>
    public IReadOnlyList<string> Hints { get; init; } = [];
    /// <summary>Set when an existing link was kept although hardware identifiers changed (spec 5.5).</summary>
    public bool HardwareChanged { get; init; }

    public static MatchResult Link(Guid id, MatchMethod m, int confidence, string? reason = null) =>
        new() { Outcome = MatchOutcome.Linked, DeviceId = id, Method = m, Confidence = confidence, Reason = reason };

    public static MatchResult Conflict(string reason, IEnumerable<Guid> devices) =>
        new() { Outcome = MatchOutcome.Conflict, Reason = reason, ConflictingDevices = devices.Distinct().ToList() };
}

/// <summary>Context for one match call that comes from persisted state.</summary>
public sealed record MatchContext
{
    public required DateTimeOffset Now { get; init; }
    /// <summary>Device the record is currently linked to, if any.</summary>
    public Guid? CurrentDeviceId { get; init; }
    /// <summary>A name-only link needs fresh evidence to become a strong link.</summary>
    public bool ExistingIsWeak { get; init; }
    /// <summary>True when hardware identifiers of a linked record changed (serial, SMBIOS UUID, manufacturer).</summary>
    public bool NeedsRevalidation { get; init; }
    /// <summary>When the record was first seen by TopFeed.</summary>
    public DateTimeOffset? RecordFirstSeen { get; init; }
}

/// <summary>
/// Pure matching logic (spec section 5): existing link → identity anchor → serial → MAC → scored hostname.
/// </summary>
public sealed class DeviceMatcher(MatchSettings settings)
{
    private readonly MatchSettings _s = settings;

    public MatchResult Match(SourceRecord record, MatchIndex index, MatchContext ctx)
    {
        var facts = RecordFacts.From(record, _s);
        var caps = SourceCapabilities.For(record.Source);

        if (record.Ownership == Ownership.Personal)
            return new MatchResult { Outcome = MatchOutcome.OutOfScope, Reason = "personal device" };
        if (facts.IsVdiNonPersistent)
            return new MatchResult { Outcome = MatchOutcome.OutOfScope, Reason = "non-persistent VDI" };

        // Step 0.1: existing link
        if (!ctx.ExistingIsWeak && ctx.CurrentDeviceId is { } current && index.Get(current) is not null)
        {
            if (!ctx.NeedsRevalidation)
                return MatchResult.Link(current, MatchMethod.Existing, 100);

            var fresh = MatchNew(facts, caps, index, ctx);
            if (fresh.Outcome is MatchOutcome.Linked && fresh.DeviceId == current) return fresh;
            if (fresh.Outcome is MatchOutcome.Linked && fresh.DeviceId != current)
                return MatchResult.Conflict("record now matches a different device", [current, fresh.DeviceId!.Value]);
            if (fresh.Outcome is MatchOutcome.Conflict) return fresh;
            // Stable source ID unchanged, hardware keys changed and nothing else claims it: keep link (motherboard swap).
            return MatchResult.Link(current, MatchMethod.Existing, 90, "hardware identifiers changed") with { HardwareChanged = true };
        }

        return MatchNew(facts, caps, index, ctx);
    }

    private MatchResult MatchNew(RecordFacts f, SourceCapabilities caps, MatchIndex index, MatchContext ctx)
    {
        // Step 0.2: identity anchors (deterministic, reported by the device itself)
        var anchorHits = f.Anchors.SelectMany(a => index.ByAnchor(a.Type, a.Value)).DistinctBy(d => d.DeviceId).ToList();
        if (anchorHits.Count == 1)
        {
            var d = anchorHits[0];
            // A different valid serial with the same anchor means a hardware change (mainboard swap); cloned IDs are
            // caught separately by the instability detector.
            var changed = f.Serial is not null && d.Serials.Count > 0 && d.Serials.All(s => s.Serial != f.Serial);
            return MatchResult.Link(d.DeviceId, MatchMethod.IdentityAnchor, 100,
                changed ? "identity anchor matched, serial differs" : null) with { HardwareChanged = changed };
        }
        if (anchorHits.Count > 1)
            return MatchResult.Conflict("identity anchors point to different devices", anchorHits.Select(d => d.DeviceId));

        // Step 1: serial (+ manufacturer)
        var hints = new List<string>();
        if (f.Serial is not null)
        {
            var hits = index.BySerial(f.Serial);
            if (hits.Count == 1)
            {
                var d = hits[0];
                var devMan = d.Serials.First(s => s.Serial == f.Serial).Manufacturer ?? d.Attributes.Manufacturer;
                if (f.Manufacturer is not null && devMan is not null && f.Manufacturer != devMan)
                    return MatchResult.Conflict($"serial matches but manufacturer differs ({f.Manufacturer} vs {devMan})", [d.DeviceId]);
                return MatchResult.Link(d.DeviceId, MatchMethod.Serial, 100);
            }
            if (hits.Count > 1)
            {
                // Manufacturer can disambiguate collisions of short generic serials.
                var byMan = f.Manufacturer is null ? [] : hits.Where(h =>
                    h.Serials.Any(s => s.Serial == f.Serial && s.Manufacturer == f.Manufacturer)).ToList();
                if (byMan.Count == 1) return MatchResult.Link(byMan[0].DeviceId, MatchMethod.Serial, 100);
                return MatchResult.Conflict("serial belongs to more than one device", hits.Select(h => h.DeviceId));
            }
            // Diagnostic: MAC points to a device with another serial → possible hardware change.
            foreach (var mac in f.CandidateMacs)
            {
                if (index.Mac(mac) is { IsShared: false, DeviceIds.Count: 1 } e)
                    hints.Add($"possible hardware change of device {e.DeviceIds.First()} (MAC {mac})");
            }
        }
        else if (!caps.NameNeedsMac)
        {
            // Step 2: MAC (only without valid serial)
            var macDevices = new HashSet<Guid>();
            foreach (var mac in f.CandidateMacs)
            {
                var e = index.Mac(mac);
                if (e is null || e.IsShared || e.DeviceIds.Count != 1) continue;
                if (ctx.Now - e.FirstSeen < _s.MacStabilityPeriod) continue;
                macDevices.Add(e.DeviceIds.First());
            }
            if (macDevices.Count == 1) return MatchResult.Link(macDevices.First(), MatchMethod.Mac, 80);
            if (macDevices.Count > 1) return MatchResult.Conflict("MAC addresses point to different devices", macDevices);
        }

        // Step 3: hostname, scored and corroborated
        var host = MatchHostname(f, caps, index, ctx);
        return host with { Hints = [.. host.Hints, .. hints] };
    }

    private MatchResult MatchHostname(RecordFacts f, SourceCapabilities caps, MatchIndex index, MatchContext ctx)
    {
        if (f.Hostname is null)
            return Unmatched(f.Serial is not null ? "serial number not found, and no hostname reported"
                : f.Anchors.Count + f.CandidateMacs.Count > 0 ? "identifiers not found, and no hostname reported" : "no usable identifier");
        if (HostnameNormalizer.IsBlocked(f.Hostname, _s.HostnameBlocklist))
        {
            // A default name (DESKTOP-XXXXXXX, ubuntu) says nothing, but a machine with a valid serial number is still
            // a real device: it is not in TOPdesk yet (the serial step found nothing) and becomes an unknown device.
            return f.Serial is not null
                ? Unmatched($"hostname '{f.Hostname}' is blocklisted; serial number not found")
                : new MatchResult { Outcome = MatchOutcome.OutOfScope, Reason = $"hostname '{f.Hostname}' is blocklisted" };
        }
        if (f.IsMobile) return Unmatched("hostname matching disabled for mobile devices");

        var candidates = index.ByHostname(f.Hostname);
        if (candidates.Count == 0) return Unmatched("hostname not found");
        var active = candidates.Where(c => c.IsActive).ToList();
        if (active.Count > 1)
            return MatchResult.Conflict($"hostname '{f.Hostname}' belongs to {active.Count} active devices", active.Select(a => a.DeviceId));

        var scored = candidates.Select(c => Score(f, c, index, ctx)).OrderByDescending(c => c.Veto is null).ThenByDescending(c => c.Score).ToList();
        var best = scored[0];
        if (best.Veto is not null)
            return new MatchResult { Outcome = MatchOutcome.Candidate, Reason = $"the name matches, but {MatchText.RuledOut(best.Veto)}", Candidates = scored };

        if (caps.NameNeedsMac)
        {
            // A MAC address known on several devices is a docking station: it says nothing about who is connected.
            var sameMac = scored.Where(c => c.Veto is null && index.Get(c.DeviceId) is { } d
                && f.ReportedMacs.Any(m => d.Attributes.Macs.Contains(m) && index.Mac(m) is not { IsShared: true })).ToList();
            if (sameMac.Count == 1)
                return new MatchResult
                {
                    Outcome = MatchOutcome.Linked, DeviceId = sameMac[0].DeviceId, Method = MatchMethod.NameAndMac,
                    Confidence = 80, Candidates = scored, Reason = "same name and MAC address",
                };
            return new MatchResult { Outcome = MatchOutcome.Candidate, Reason = "only the name matches, please confirm", Candidates = scored };
        }

        var second = scored.Skip(1).Where(c => c.Veto is null).Select(c => c.Score).DefaultIfEmpty(int.MinValue).First();
        var lead = second == int.MinValue ? int.MaxValue : best.Score - second;
        var h = _s.Hostname;

        if (best.Score >= h.MatchThreshold && lead >= h.RequiredLead)
            return new MatchResult
            {
                Outcome = MatchOutcome.Linked, DeviceId = best.DeviceId, Method = MatchMethod.HostnameScored,
                Confidence = 60, Candidates = scored, Reason = $"hostname score {best.Score}",
            };
        // Attach-only sources (AD without anchor) rarely have corroborating data. A unique, uncontradicted
        // hostname is enough for a weak link, which is used only for ghost detection and the source's own last_seen.
        if (caps.AttachOnly && candidates.Count == 1 && best.Score >= h.WeakLinkThreshold)
            return new MatchResult
            {
                Outcome = MatchOutcome.WeakLinked, DeviceId = best.DeviceId, Method = MatchMethod.HostnameWeak,
                Confidence = 40, Candidates = scored, Reason = $"weak hostname score {best.Score}",
            };
        return new MatchResult
        {
            Outcome = MatchOutcome.Candidate, Candidates = scored,
            Reason = best.Score >= h.MatchThreshold
                ? $"the name matches several assets, and none stands out (score {best.Score}, {lead} ahead of the next)"
                : $"the name matches, but little else confirms it (score {best.Score}, {h.MatchThreshold} needed)",
        };
    }

    private CandidateScore Score(RecordFacts f, DeviceSnapshot d, MatchIndex index, MatchContext ctx)
    {
        var h = _s.Hostname;
        var ev = new List<Evidence>();
        var a = f.Attributes;
        var b = d.Attributes;
        string? veto = null;
        // Linked only by serial number or by name and MAC address: how long the name was silent, or a new ID after a
        // reinstallation, does not speak against the same network card.
        var nameNeedsMac = SourceCapabilities.For(f.Record.Source).NameNeedsMac;

        void Veto(string attr, string? rv, string? dv)
        {
            ev.Add(new Evidence(attr, rv, dv, 0, true));
            veto ??= attr;
        }

        // Vetoes
        if (f.Serial is not null && d.Serials.Count > 0 && d.Serials.All(s => s.Serial != f.Serial))
            Veto("serial", f.Serial, string.Join(",", d.Serials.Select(s => s.Serial)));
        foreach (var type in f.Anchors.Select(x => x.Type).Distinct().Where(t => !(nameNeedsMac && t == AnchorType.SplashtopId)))
        {
            var mine = f.Anchors.Where(x => x.Type == type).Select(x => x.Value).ToHashSet();
            var theirs = d.Anchors.Where(x => x.Type == type).Select(x => x.Value.ToLowerInvariant()).ToHashSet();
            if (theirs.Count > 0 && !mine.Overlaps(theirs)) Veto($"anchor:{type}", string.Join(",", mine), string.Join(",", theirs));
        }
        if (a.Manufacturer is not null && b.Manufacturer is not null && a.Manufacturer != b.Manufacturer)
            Veto("manufacturer", a.Manufacturer, b.Manufacturer);
        if (a.OsFamily != OsFamily.Unknown && b.OsFamily != OsFamily.Unknown && a.OsFamily != b.OsFamily)
            Veto("os_family", a.OsFamily.ToString(), b.OsFamily.ToString());
        if (!nameNeedsMac && d.LastStrongSeen is { } lss && ctx.RecordFirstSeen is { } rfs && rfs - lss > h.HandoverGap)
            Veto("handover", rfs.ToString("O"), lss.ToString("O"));

        // Scoring
        var score = 0;
        void Add(string attr, string? rv, string? dv, int pts)
        {
            ev.Add(new Evidence(attr, rv, dv, pts));
            score += pts;
        }

        if (a.Domain is not null && a.OuPath is not null && a.Domain == b.Domain && a.OuPath == b.OuPath)
            Add("domain_ou", $"{a.Domain}/{a.OuPath}", $"{b.Domain}/{b.OuPath}", h.DomainOu);

        if (a.ModelFamily is not null && b.ModelFamily is not null && SameModel(a, b) is { } sameModel)
        {
            if (sameModel)
            {
                var pts = Math.Max(h.ModelMin, (int)Math.Round(h.ModelMax * (1 - index.ModelShare(a.ModelFamily))));
                Add("model", a.ModelFamily, b.ModelFamily, pts);
            }
            else
            {
                Add("model_mismatch", a.ModelFamily, b.ModelFamily, h.ModelMismatchPenalty);
            }
        }

        if (a.RamMb is not null && b.RamMb is not null && a.DiskTotalGb is not null && b.DiskTotalGb is not null)
        {
            var ramOk = Within(a.RamMb.Value, b.RamMb.Value, 0.05);
            var diskOk = Within(a.DiskTotalGb.Value, b.DiskTotalGb.Value, 0.05);
            var cpuOk = a.Cpu is null || b.Cpu is null || a.Cpu == b.Cpu;
            if (ramOk && diskOk && cpuOk) Add("hardware", $"{a.RamMb}MB/{a.DiskTotalGb}GB", $"{b.RamMb}MB/{b.DiskTotalGb}GB", h.HardwareFingerprint);
            else if (!Within(a.RamMb.Value, b.RamMb.Value, 0.25) || !Within(a.DiskTotalGb.Value, b.DiskTotalGb.Value, 0.25))
                Add("hardware_mismatch", $"{a.RamMb}MB/{a.DiskTotalGb}GB", $"{b.RamMb}MB/{b.DiskTotalGb}GB", h.HardwareMismatchPenalty);
        }

        if (a.OsBuild is not null && a.OsBuild == b.OsBuild) Add("os_build", a.OsBuild, b.OsBuild, h.OsBuild);

        var userA = a.PrimaryUser ?? a.LastLoggedOnUser;
        if (!b.IsSharedDevice && userA is not null && (SameUser(userA, b.PrimaryUser) || SameUser(userA, b.LastLoggedOnUser)))
            Add("user", userA, b.PrimaryUser ?? b.LastLoggedOnUser, h.User);

        var ipMatch = a.RecentIps.FirstOrDefault(ra => !IsIgnoredIp(ra.Ip) && b.RecentIps.Any(rb =>
            rb.Ip == ra.Ip && (rb.SeenAt - ra.SeenAt).Duration() <= h.IpWindow));
        if (ipMatch.Ip is not null) Add("ip", ipMatch.Ip, ipMatch.Ip, h.SameIp);

        // The same name and MAC address. Azure and vCenter assign a network interface to one VM. CrowdStrike and Intune report its MAC without a type, so
        // it does not seed the MAC index, but together with the same name it is the same machine.
        if (f.Record.Source is SourceKind.Azure or SourceKind.VCenter or SourceKind.Splashtop or SourceKind.TenableOt && f.ReportedMacs.FirstOrDefault(b.Macs.Contains) is { } mac)
            Add("vm_mac", mac, mac, h.SameVmMac);

        if (d.LastStrongSeen is { } seen && ctx.Now - seen <= h.ContinuityWindow
            && f.Record.LastSeen is { } rs && ctx.Now - rs <= h.ContinuityWindow)
            Add("temporal_continuity", rs.ToString("O"), seen.ToString("O"), h.TemporalContinuity);

        return new CandidateScore(d.DeviceId, score, ev, veto);
    }

    /// <summary>
    /// Whether two devices are the same model; null when that cannot be told. Two different numbers of Lenovo are two different
    /// computers, also when they share the name. A number whose name nobody knows yet says nothing about a name.
    /// </summary>
    private static bool? SameModel(DeviceAttributes a, DeviceAttributes b)
    {
        if (LenovoModels.SameNumber(a.ModelNumber, b.ModelNumber) is { } same) return same;
        if (a.ModelFamily == b.ModelFamily) return true;
        return Unnamed(a, b) || Unnamed(b, a) ? null : false;

        static bool Unnamed(DeviceAttributes x, DeviceAttributes other) =>
            x.ModelNumber is not null && x.ModelNumber == x.ModelFamily && other.Manufacturer is null or LenovoModels.Manufacturer;
    }

    private bool IsIgnoredIp(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return true;
        if (IPAddress.IsLoopback(addr)) return true;
        foreach (var range in _s.Hostname.IgnoredIpRanges)
        {
            if (IPNetwork.TryParse(range, out var net) && net.Contains(addr)) return true;
        }
        return false;
    }

    /// <summary>
    /// Sources name users differently: the agent reports DOMAIN\user, Intune the UPN user@domain, Unix a plain login.
    /// They are compared by the account name only (UPN prefix and sAMAccountName are usually the same).
    /// </summary>
    public static bool SameUser(string? a, string? b) => Account(a) is { } x && x == Account(b);

    private static string? Account(string? user)
    {
        if (string.IsNullOrWhiteSpace(user)) return null;
        var u = user.Trim().ToLowerInvariant();
        var slash = u.LastIndexOf('\\');
        if (slash >= 0) u = u[(slash + 1)..];
        var at = u.IndexOf('@');
        if (at > 0) u = u[..at];
        return u.Length == 0 ? null : u;
    }

    private static bool Within(long a, long b, double tolerance) =>
        Math.Abs(a - b) <= Math.Max(a, b) * tolerance;

    private static MatchResult Unmatched(string reason) => new() { Outcome = MatchOutcome.Unmatched, Reason = reason };
}
