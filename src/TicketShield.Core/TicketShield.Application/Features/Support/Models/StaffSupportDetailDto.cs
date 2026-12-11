namespace TicketShield.Application.Features.Support.Models;

public sealed record StaffSupportDetailDto(
    SupportRequestDetailDto Request,
    StaffSupportContext360Dto Context);
