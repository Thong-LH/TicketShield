using TicketShield.Domain.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Domain.Entities;

public class Dispute : BaseEntity
{
    public Guid EscrowId { get; set; }
    public Guid BuyerId { get; set; }
    public string DisputeCode { get; set; } = string.Empty;
    public DisputeReasonCode ReasonCode { get; set; } = DisputeReasonCode.TicketInvalid;
    public string Description { get; set; } = string.Empty;
    public DisputeStatus Status { get; set; } = DisputeStatus.Open;
    public DisputeResolution? Resolution { get; set; }
    public decimal RefundAmount { get; set; } = 0;
    public string? AdminNotes { get; set; }
    public string? Recommendation { get; set; }
    public DateTimeOffset? HarvestedAt { get; set; }
    public string? GateLogSnapshot { get; set; }
    public string? DisputedTicketCode { get; set; }
    public Guid? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? OpenedByStaffId { get; set; }
    public bool OpenedOnBehalf { get; set; }
    /// <summary>BR-D06: true when nobody decided within 72 hours and the system decided.</summary>
    public bool ResolvedBySystem { get; set; }
    /// <summary>BR-D06: when admins were warned that the dispute had waited 48 hours.</summary>
    public DateTimeOffset? EscalatedAt { get; set; }
    /// <summary>Last time the 72-hour automatic decision could not be applied (admins are told once).</summary>
    public DateTimeOffset? AutoResolveFailedAt { get; set; }
    public string? AutoResolveError { get; set; }

    /// <summary>Organizer escalation workflow: null | PENDING | RESOLVED | REFUND_RECOMMENDED | REJECTED.</summary>
    public string? OrganizerReviewStatus { get; set; }
    public DateTimeOffset? OrganizerForwardedAt { get; set; }
    public string? OrganizerForwardNote { get; set; }
    public DateTimeOffset? OrganizerRespondedAt { get; set; }
    public string? OrganizerResponseNote { get; set; }

    // Navigation
    public EscrowTransaction Escrow { get; set; } = null!;
    public ShadowUser Buyer { get; set; } = null!;
    public ShadowUser? Resolver { get; set; }
    public ICollection<DisputeEvidence> Evidences { get; set; } = new List<DisputeEvidence>();
    public ICollection<DisputeMessage> Messages { get; set; } = new List<DisputeMessage>();
}
