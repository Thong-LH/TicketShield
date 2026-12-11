using TicketShield.Domain.Common;

namespace TicketShield.Domain.Entities;

public class SupportRequestMessage : BaseEntity
{
    public Guid SupportRequestId { get; set; }
    public Guid? SenderId { get; set; }
    public string SenderRole { get; set; } = "Customer"; // Customer, Moderator, Admin, System
    public string Content { get; set; } = string.Empty;
    public string? AttachmentUrl { get; set; }
    public bool IsInternal { get; set; }

    public SupportRequest SupportRequest { get; set; } = null!;
    public ShadowUser? Sender { get; set; }
}
