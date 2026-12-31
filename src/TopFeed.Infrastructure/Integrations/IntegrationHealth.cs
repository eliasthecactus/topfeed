namespace TopFeed.Infrastructure.Integrations;

/// <summary>Health of an integration, the same in the admin UI and in /api/v1/health.</summary>
public static class IntegrationHealth
{
    /// <summary>
    /// Healthy, Degraded, Unhealthy or Disabled. A source is read at the first scheduler tick after its interval, so it
    /// counts as late after twice the larger of the two; TOPdesk, the push agent and Lenovo are handled in every run.
    /// </summary>
    public static string Of(Persistence.IntegrationEntity i, int schedulerMinutes, DateTimeOffset now)
    {
        // The proxy sends it and TopFeed does not take it: somebody has to do something.
        if (i is { ProxyProblem: not null, ProxyState: Persistence.ProxiedState.On, Paused: false }) return "Unhealthy";
        if (!i.Enabled) return "Disabled";
        if (i.ConsecutiveFailures >= 3) return "Unhealthy";
        var own = Enum.TryParse<IntegrationType>(i.Type, out var t) && IntegrationRules.HasOwnInterval(t) ? i.IntervalMinutes : 0;
        return i.LastSuccessAt is null || now - i.LastSuccessAt > LateAfter(own, schedulerMinutes, i.ProxyId is not null) || i.LastError is not null ? "Degraded" : "Healthy";
    }

    /// <summary>
    /// The age after which a successful read is late: twice the larger of the two intervals. What a proxy read also waits for
    /// the next sync run, so both intervals count there.
    /// </summary>
    public static TimeSpan LateAfter(int intervalMinutes, int schedulerMinutes, bool byProxy)
    {
        var scheduler = Math.Max(1, schedulerMinutes);
        return TimeSpan.FromMinutes(2 * (byProxy ? intervalMinutes + scheduler : Math.Max(intervalMinutes, scheduler)));
    }
}
