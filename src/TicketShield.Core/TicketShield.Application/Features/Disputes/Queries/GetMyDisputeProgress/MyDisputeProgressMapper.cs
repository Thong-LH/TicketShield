using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Disputes.Queries.GetMyDisputeProgress;

public enum DisputeViewerRole
{
    Buyer,
    Seller
}

public static class MyDisputeProgressMapper
{
    public const string StepSubmitted = "SUBMITTED";
    public const string StepGateLogCheck = "GATE_LOG_CHECK";
    public const string StepOrganizerReview = "ORGANIZER_REVIEW";
    public const string StepResolved = "RESOLVED";

    public const string StateDone = "DONE";
    public const string StateCurrent = "CURRENT";
    public const string StatePending = "PENDING";
    public const string StateSkipped = "SKIPPED";

    public const string BuyerRefundedMessage = "Your dispute was accepted. See the refund amount below.";
    public const string BuyerResolvedByOrganizerMessage = "Your dispute has been resolved with the event organizer. See the resolution note below.";
    public const string BuyerRejectedMessage = "Your dispute had insufficient grounds for a refund. Payment has been released to the seller.";
    public const string SellerRefundedMessage = "The buyer's dispute was accepted.";
    public const string SellerResolvedByOrganizerMessage = "The dispute was resolved with the event organizer. Ticket sale proceeds will be transferred to you.";
    public const string SellerRejectedMessage = "The buyer's dispute was rejected. Ticket sale proceeds will be transferred to you.";

    // Cần dispute đã nạp Escrow và Escrow.PayoutTransaction.
    public static MyDisputeProgressDto Build(Dispute dispute, DisputeViewerRole viewer)
    {
        var decided = dispute.Status is DisputeStatus.Resolved or DisputeStatus.Rejected;
        var resolution = decided ? dispute.Resolution : null;

        return new MyDisputeProgressDto
        {
            DisputeId = dispute.Id,
            DisputeCode = dispute.DisputeCode,
            ViewerRole = viewer == DisputeViewerRole.Buyer ? "BUYER" : "SELLER",
            ReasonCode = dispute.ReasonCode,
            Status = decided ? dispute.Status.ToString().ToUpperInvariant() : "OPEN",
            CreatedAt = dispute.CreatedAt,
            Description = viewer == DisputeViewerRole.Buyer ? dispute.Description : null,
            Timeline = BuildTimeline(dispute, decided),
            Outcome = resolution switch
            {
                DisputeResolution.RefundBuyer => "REFUND_BUYER",
                DisputeResolution.ReleaseSeller => dispute.Status == DisputeStatus.Resolved ? "RESOLVED_BY_ORGANIZER" : "RELEASE_SELLER",
                _ => null
            },
            ResolutionMessage = BuildMessage(dispute.Status, resolution, viewer),
            ResolutionNote = decided ? dispute.AdminNotes : null,
            OrganizerReviewStatus = dispute.OrganizerReviewStatus,
            OrganizerResponseNote = decided ? dispute.OrganizerResponseNote : null,
            Money = BuildMoney(dispute, resolution, viewer)
        };
    }

    private static List<DisputeTimelineStepDto> BuildTimeline(Dispute dispute, bool decided)
    {
        var harvested = dispute.HarvestedAt.HasValue;

        var gateLog = new DisputeTimelineStepDto { Step = StepGateLogCheck };
        if (harvested)
        {
            gateLog.State = StateDone;
            gateLog.At = dispute.HarvestedAt;
        }
        else
        {
            gateLog.State = decided ? StateSkipped : StateCurrent;
        }

        var resolved = new DisputeTimelineStepDto { Step = StepResolved };
        if (decided)
        {
            resolved.State = StateDone;
            resolved.At = dispute.ResolvedAt;
        }
        else
        {
            resolved.State = harvested ? StateCurrent : StatePending;
        }

        var steps = new List<DisputeTimelineStepDto>
        {
            new() { Step = StepSubmitted, State = StateDone, At = dispute.CreatedAt },
            gateLog,
        };

        if (!string.IsNullOrWhiteSpace(dispute.OrganizerReviewStatus))
        {
            var responded = dispute.OrganizerRespondedAt.HasValue;
            steps.Add(new DisputeTimelineStepDto
            {
                Step = StepOrganizerReview,
                State = responded ? StateDone : (decided ? StateSkipped : StateCurrent),
                At = responded ? dispute.OrganizerRespondedAt : dispute.OrganizerForwardedAt,
            });
        }

        steps.Add(resolved);
        return steps;
    }

    private static string? BuildMessage(DisputeStatus status, DisputeResolution? resolution, DisputeViewerRole viewer) =>
        (status, resolution, viewer) switch
        {
            (_, DisputeResolution.RefundBuyer, DisputeViewerRole.Buyer) => BuyerRefundedMessage,
            (DisputeStatus.Resolved, DisputeResolution.ReleaseSeller, DisputeViewerRole.Buyer) => BuyerResolvedByOrganizerMessage,
            (_, DisputeResolution.ReleaseSeller, DisputeViewerRole.Buyer) => BuyerRejectedMessage,
            (_, DisputeResolution.RefundBuyer, DisputeViewerRole.Seller) => SellerRefundedMessage,
            (DisputeStatus.Resolved, DisputeResolution.ReleaseSeller, DisputeViewerRole.Seller) => SellerResolvedByOrganizerMessage,
            (_, DisputeResolution.ReleaseSeller, DisputeViewerRole.Seller) => SellerRejectedMessage,
            _ => null
        };

    private static DisputeMoneyDto? BuildMoney(Dispute dispute, DisputeResolution? resolution, DisputeViewerRole viewer)
    {
        if (resolution == DisputeResolution.RefundBuyer && viewer == DisputeViewerRole.Buyer)
        {
            return new DisputeMoneyDto
            {
                Kind = "REFUND",
                Amount = dispute.RefundAmount,
                Status = dispute.Escrow?.Status == EscrowStatus.Refunded ? "COMPLETED" : "APPROVED",
                ProcessedAt = dispute.Escrow?.Status == EscrowStatus.Refunded ? dispute.Escrow.UpdatedAt : null
            };
        }

        if (viewer == DisputeViewerRole.Seller &&
            (resolution == DisputeResolution.ReleaseSeller ||
             (resolution == DisputeResolution.RefundBuyer && dispute.Escrow?.PayoutTransaction != null)))
        {
            var payout = dispute.Escrow?.PayoutTransaction;
            return new DisputeMoneyDto
            {
                Kind = "PAYOUT",
                Amount = payout?.Amount ?? dispute.Escrow?.NetSellerPayout ?? 0,
                Status = (payout?.Status ?? PayoutStatus.Pending).ToString().ToUpperInvariant(),
                ProcessedAt = payout?.ProcessedAt
            };
        }

        return null;
    }
}
