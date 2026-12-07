using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using Xunit;

namespace TicketShield.UnitTests.Features.Disputes;

/// <summary>BR-D06 (amended): what the system decides for a dispute nobody decided within 72 hours.</summary>
public class DisputeAutoResolutionTests
{
    [Theory]
    [InlineData(DisputeRecommendation.RecommendRefund, DisputeDecision.Approve)]
    [InlineData(DisputeRecommendation.RecommendRejectFraud, DisputeDecision.Reject)]
    [InlineData(null, DisputeDecision.Approve)]
    public void Decide_follows_the_gate_log_and_refunds_when_it_proves_nothing(string? recommendation, DisputeDecision expected)
    {
        Assert.Equal(expected, DisputeAutoResolution.Decide(recommendation));
        Assert.Contains("72 hours", DisputeAutoResolution.Reason(recommendation));
    }

    [Fact]
    public void Admins_are_warned_before_the_system_decides()
    {
        Assert.Equal(TimeSpan.FromHours(48), DisputeAutoResolution.EscalateAfter);
        Assert.Equal(TimeSpan.FromHours(72), DisputeAutoResolution.DecideAfter);
    }
}
