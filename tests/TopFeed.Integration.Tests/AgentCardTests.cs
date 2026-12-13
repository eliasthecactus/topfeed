using TopFeed.Host.Agent;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Integration.Tests;

public sealed class AgentCardTests
{
    private static AgentEnrollmentEntity Waiting(string? version = "1.6.0") => new()
    {
        AgentId = "a1", Status = "pending", AgentVersion = version, RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-8), LastContactAt = DateTimeOffset.UtcNow.AddMinutes(-8),
    };

    [Fact]
    public void A_new_agent_that_has_not_checked_in_is_not_called_old()
    {
        var e = Waiting();
        Assert.Equal(AgentCard.NotKnownYet, AgentCard.Updates(e));
        Assert.Equal(AgentCard.NotKnownYet, AgentCard.Extensions(e));
        Assert.Equal("None since it registered 8 min ago", AgentCard.LastCheckIn(e));
        Assert.Equal("None received yet", AgentCard.LastReport(e));
        Assert.Equal("Waiting for approval (registered 8 min ago)", AgentCard.Registration(e));
        e.UpdateRequestedAt = DateTimeOffset.UtcNow;
        Assert.Contains("after approval", AgentCard.Update(e));

        // Unknown version: not known yet either.
        Assert.Equal(AgentCard.NotKnownYet, AgentCard.Extensions(Waiting(null)));
    }

    [Fact]
    public void An_agent_before_1_5_is_still_described_as_such()
    {
        var e = Waiting("1.4.2");
        e.Status = "approved";
        Assert.Equal("Not supported (agent before 1.5)", AgentCard.Extensions(e));
        Assert.Equal("Allowed (agent before 1.5, no setting)", AgentCard.Updates(e));
        Assert.Equal("Does not check in (agents before 1.3)", AgentCard.LastCheckIn(Waiting("1.2.0")));
        Assert.StartsWith("Before this TopFeed version", AgentCard.LastReport(e));
    }

    [Fact]
    public void A_refused_inventory_is_shown_with_its_reason()
    {
        var e = Waiting();
        e.LastRefusedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        e.LastRefusal = "invalid JSON at $.hardware.model";
        Assert.Equal("Refused 3 min ago: invalid JSON at $.hardware.model", AgentCard.LastReport(e));

        e.LastReportAt = DateTimeOffset.UtcNow.AddHours(-2);
        Assert.StartsWith("Refused 3 min ago: invalid JSON at $.hardware.model. Last accepted 2 h ago", AgentCard.LastReport(e));

        e.LastReportAt = DateTimeOffset.UtcNow;
        Assert.DoesNotContain("Refused", AgentCard.LastReport(e));
    }
}
