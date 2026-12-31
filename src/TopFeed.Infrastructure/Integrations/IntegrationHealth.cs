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
        if (!i.Enabled) return "Disabled";
        if (i.ConsecutiveFailures >= 3) return "Unhealthy";
        var own = Enum.TryParse<IntegrationType>(i.Type, out var t) && IntegrationRules.HasOwnInterval(t) ? i.IntervalMinutes : 0;
        var expected = TimeSpan.FromMinutes(2 * Math.Max(own, Math.Max(1, schedulerMinutes)));
        return i.LastSuccessAt is null || now - i.LastSuccessAt > expected || i.LastError is not null ? "Degraded" : "Healthy";
    }
}
