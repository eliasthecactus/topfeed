using System.Threading.RateLimiting;

namespace TopFeed.Host.Api;

public enum AgentLimit { Ingest, CheckIn, Extension }

/// <summary>
/// Limits per agent and hour (spec 8.1), counted for authenticated agents only: the endpoint asks after the agent's
/// credential was checked, with the ID of that credential (the enrolment row, not the agent ID: a second, waiting
/// registration for the same agent ID has its own window and cannot use up the approved agent's requests). The <c>X-Agent-Id</c> header alone opens no window, so
/// somebody who knows (or makes up) an agent ID can neither use up that agent's requests nor make the server keep a
/// window per made-up ID. Requests without a valid credential are held by the limits per client address only.
/// </summary>
public sealed class AgentRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string>[] _limiters;

    public AgentRateLimiter(IConfiguration config)
    {
        _limiters =
        [
            Create(config.GetValue("Ingest:PerAgentPerHour", 10)),
            Create(config.GetValue("Ingest:CheckInsPerAgentPerHour", 30)),
            Create(config.GetValue("Ingest:ExtensionDownloadsPerAgentPerHour", 120)),
        ];
    }

    private static PartitionedRateLimiter<string> Create(int perHour) =>
        PartitionedRateLimiter.Create<string, string>(agentId => RateLimitPartition.GetFixedWindowLimiter(agentId,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, perHour), Window = TimeSpan.FromHours(1), QueueLimit = 0 }),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Counts one request of an authenticated agent. False when its limit for this hour is used up.</summary>
    public bool TryAcquire(AgentLimit limit, string credentialId)
    {
        using var lease = _limiters[(int)limit].AttemptAcquire(credentialId);
        return lease.IsAcquired;
    }

    public void Dispose()
    {
        foreach (var l in _limiters) l.Dispose();
    }
}
