using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;

namespace TicketShield.Application.Features.Disputes;

/// <summary>
/// BR-D06 (amended): staff have 72 hours to decide a dispute. At 48 hours admins are warned once;
/// at 72 hours the system decides from the gate-log recommendation (BR-D04).
/// </summary>
public static class DisputeAutoResolution
{
    public static readonly TimeSpan EscalateAfter = TimeSpan.FromHours(48);
    public static readonly TimeSpan DecideAfter = TimeSpan.FromHours(72);

    /// <summary>The account recorded as the decider when the system decides.</summary>
    public static readonly Guid SystemUserId = Guid.Parse("00000000-0000-4000-8000-0000000d0006");
    public const string SystemEmail = "system@ticketshield.local";
    public const string SystemName = "TicketShield (automatic decision)";

    /// <summary>
    /// RECOMMEND_REJECT_FRAUD: the buyer entered the event, so the seller is paid by the normal flow.
    /// RECOMMEND_REFUND or no recommendation: the buyer is refunded (the platform could not prove the ticket worked).
    /// </summary>
    public static DisputeDecision Decide(string? recommendation) =>
        recommendation == DisputeRecommendation.RecommendRejectFraud
            ? DisputeDecision.Reject
            : DisputeDecision.Approve;

    public static string Reason(string? recommendation) => recommendation switch
    {
        DisputeRecommendation.RecommendRejectFraud =>
            "Decided automatically after 72 hours without a staff decision: the gate log shows the buyer entered the event, so the seller is paid.",
        DisputeRecommendation.RecommendRefund =>
            "Decided automatically after 72 hours without a staff decision: the gate log supports the buyer, so the buyer is refunded.",
        _ =>
            "Decided automatically after 72 hours without a staff decision: the gate log could not prove the ticket worked, so the buyer is refunded."
    };
}
