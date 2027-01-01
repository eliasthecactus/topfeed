using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TopFeed.Core.Dns;
using TopFeed.Sources.Storage;

namespace TopFeed.Sources.Proxies;

/// <summary>
/// What an integration proxy and TopFeed say to each other. The proxy always asks, TopFeed only answers. TopFeed never sends
/// settings, credentials or programs: only whether the proxy is approved, and which integrations are paused or should be read now.
/// </summary>
public static class ProxyProtocol
{
    /// <summary>The version this program speaks. A proxy that speaks a newer one than TopFeed is told to wait for the update of TopFeed.</summary>
    public const int Version = 1;
    /// <summary>The oldest version TopFeed still understands.</summary>
    public const int Oldest = 1;

    public const string Root = "/api/v1/proxy";
    public const string Enroll = Root + "/enroll", CheckIn = Root + "/checkin", Snapshots = Root + "/snapshots";
    /// <summary>In front of the path of a push agent whose request the proxy passes on.</summary>
    public const string Agents = Root + "/agents";

    public const string SecretHeader = "X-Proxy-Secret";
    public const string VersionHeader = "X-Proxy-Protocol";
    /// <summary>With a request of a push agent: the address the proxy saw it from.</summary>
    public const string AgentAddressHeader = "X-Proxy-Agent-Address";

    /// <summary>How often a proxy contacts TopFeed.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public const int MaxIntegrations = 100;
    public const int MaxParts = 500;
    public const int MaxRecords = 1_000_000;

    /// <summary>ID of an integration, in TopFeed and in a proxy.</summary>
    public const string IdPattern = @"^[a-z0-9][a-z0-9-]{1,40}\z";

    /// <summary>What a side says may be missing, but not null where the other one relies on it.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(Json.Options) { RespectNullableAnnotations = true, MaxDepth = 32 };

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static bool LooksLikeSecret(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    /// <summary>What TopFeed stores instead of the secret.</summary>
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>
    /// A short code that both sides show, so that an admin approves the proxy in front of them and not another one: 60 bits
    /// of a hash of the secret's hash, without letters and digits that look alike.
    /// </summary>
    public static string Code(string secretHash)
    {
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("topfeed-proxy-code:" + secretHash));
        var code = new string([.. hash.Take(12).Select(b => alphabet[b % 32])]);
        return $"{code[..4]}-{code[4..8]}-{code[8..]}";
    }

    /// <summary>The requests of push agents a proxy passes on. Everything else is not its business.</summary>
    public static bool IsAgentRequest(string method, string path) => method switch
    {
        "POST" => path is "/api/v1/agent/enroll" or "/api/v1/agent/checkin" or "/api/v1/ingest/device",
        "GET" => path is "/agent/windows" or "/agent/unix" or "/agent/topfeed-agent.ps1" or "/agent/topfeed-agent.sh"
            || path.StartsWith(Extensions, StringComparison.Ordinal) && IsExtensionName(path[Extensions.Length..]),
        _ => false,
    };

    private const string Extensions = "/api/v1/agent/extensions/";

    // The rule for the names of extensions. Without it an encoded slash (..%2F) would get through, which something in front of
    // TopFeed could take for another page.
    private static bool IsExtensionName(string name) => name.Length is > 0 and <= 40 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');
}

/// <summary>Where a proxy stands in TopFeed.</summary>
public static class ProxyStatus
{
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected", Revoked = "revoked";
    /// <summary>TopFeed does not know this secret: the proxy registers (again).</summary>
    public const string Unknown = "unknown";
    /// <summary>One side has to be updated first.</summary>
    public const string UpdateTopFeed = "update_topfeed", UpdateProxy = "update_proxy";
    /// <summary>Too many proxies are waiting already.</summary>
    public const string Throttled = "throttled";
}

/// <summary>What a proxy says about itself.</summary>
public record ProxyHello
{
    public string Name { get; init; } = "";
    public string? Hostname { get; init; }
    public string? ProgramVersion { get; init; }
}

/// <summary>The regular contact.</summary>
public sealed record ProxyCheckIn : ProxyHello
{
    /// <summary>The clock of the proxy. TopFeed converts all times in this request to its own clock with it.</summary>
    public DateTimeOffset SentAt { get; init; }
    /// <summary>The proxy passes on requests of push agents, which reach it under <see cref="AgentAddress"/>.</summary>
    public bool PassesOnAgents { get; init; }
    public string? AgentAddress { get; init; }
    public IReadOnlyList<ProxyIntegration> Integrations { get; init; } = [];
}

/// <summary>An integration that is set up in a proxy, also one that is switched off there.</summary>
public sealed record ProxyIntegration
{
    /// <summary>Its ID in the proxy. TopFeed gives it one of its own.</summary>
    public string Key { get; init; } = "";
    public string Type { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public bool UseFake { get; init; }
    public int IntervalMinutes { get; init; } = 60;
    /// <summary>The settings TopFeed needs (<see cref="SettingDescriptor.Shared"/>), never a secret.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public ProxyAttempt? Last { get; init; }
    /// <summary>The request to read now (<see cref="ProxyOrder.Read"/>) that the last attempt answered.</summary>
    public string? Answered { get; init; }
}

/// <summary>The last time the proxy read the system. An ID of its own, so that TopFeed counts every failure once.</summary>
public sealed record ProxyAttempt(Guid Id, DateTimeOffset At, string? Error = null);

public sealed record ProxyAnswer(string Status, string? Message = null)
{
    /// <summary>The name TopFeed shows for this proxy.</summary>
    public string? Name { get; init; }
    public IReadOnlyList<ProxyOrder> Integrations { get; init; } = [];
    /// <summary>This TopFeed takes DNS zones with a delivery. One before 0.28 would refuse the delivery.</summary>
    public bool TakesDns { get; init; }
}

/// <param name="Paused">Paused in TopFeed: the proxy reads and sends nothing.</param>
/// <param name="Read">Somebody asked for a read now. The proxy answers with this value once it has read.</param>
/// <param name="Problem">Why TopFeed does not take this integration.</param>
public sealed record ProxyOrder(string Key, bool Paused, string? Read = null, string? Problem = null);

/// <summary>Announces everything one integration returned in one read. The records follow in parts.</summary>
public sealed record ProxySnapshot
{
    /// <summary>The same as <see cref="ProxyAttempt.Id"/>: TopFeed takes every read once.</summary>
    public Guid Id { get; init; }
    public string Integration { get; init; } = "";
    public DateTimeOffset SentAt { get; init; }
    public DateTimeOffset ReadAt { get; init; }
    public int Parts { get; init; }
    /// <summary>So many of the parts, the last ones, have DNS zones and no records.</summary>
    public int DnsParts { get; init; }
    /// <inheritdoc cref="DnsReading.IsComplete"/>
    public bool DnsComplete { get; init; }
    public int Records { get; init; }
    /// <inheritdoc cref="SourceFetchResult.IsComplete"/>
    public bool IsComplete { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Answers { get; init; }
}

/// <param name="Missing">Parts TopFeed does not have yet; empty when it has all of them.</param>
public sealed record ProxySnapshotAnswer(string Status, IReadOnlyList<int> Missing, string? Message = null)
{
    /// <summary>Send the missing parts; TopFeed has everything; TopFeed does not take it (paused, or not known).</summary>
    public const string Send = "send", Done = "done", Refused = "refused";
}
