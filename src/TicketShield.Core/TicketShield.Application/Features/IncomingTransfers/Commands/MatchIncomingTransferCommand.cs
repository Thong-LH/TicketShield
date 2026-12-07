using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.IncomingTransfers.Commands;

/// <summary>
/// BR-E07: an admin matches an unmatched transfer to an order after the buyer sent a receipt. The transfer is
/// then applied exactly like a SePay payment with that code: same amount, hold-time and duplicate checks.
/// </summary>
public class MatchIncomingTransferCommand : IRequest<ApiResponse<ProcessSePayWebhookResponse>>
{
    public Guid IncomingTransferId { get; set; }
    public string PaymentReference { get; set; } = string.Empty;
}

public class MatchIncomingTransferCommandHandler(
    ITicketShieldDbContext db,
    ISender mediator,
    ICurrentUserService? currentUser = null) : IRequestHandler<MatchIncomingTransferCommand, ApiResponse<ProcessSePayWebhookResponse>>
{
    public async Task<ApiResponse<ProcessSePayWebhookResponse>> Handle(MatchIncomingTransferCommand request, CancellationToken cancellationToken)
    {
        if (currentUser is not { IsAuthenticated: true, UserId: { } adminId } || currentUser.Role != "Admin")
        {
            throw new ForbiddenAccessException("Only an admin can match a transfer to an order.");
        }

        var code = (request.PaymentReference ?? string.Empty).Trim().ToUpperInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^TS[A-Z0-9]{8}$"))
        {
            throw new BusinessRuleViolationException("Enter the order's payment code (TS followed by 8 letters or digits).");
        }

        var transfer = await db.IncomingTransfers.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == request.IncomingTransferId, cancellationToken)
            ?? throw new NotFoundException("Incoming transfer", request.IncomingTransferId);
        if (!IncomingTransferRules.CanMatch(transfer, DateTimeOffset.UtcNow))
        {
            throw new BusinessRuleViolationException(
                "This transfer can no longer be matched: it is not unmatched, it is already being returned, or its 72 hours are over.");
        }

        var payload = JsonSerializer.Deserialize<SePayWebhookRequest>(transfer.RawPayload) ?? new SePayWebhookRequest();
        payload.TransferType = "in";
        payload.TransferAmount = transfer.Amount;
        payload.ReferenceCode = transfer.BankReference;
        return await mediator.Send(new ProcessSePayWebhookCommand(payload)
        {
            IncomingTransferId = transfer.Id,
            ManualPaymentReference = code,
            MatchedBy = adminId,
            IsSimulated = transfer.IsSimulated
        }, cancellationToken);
    }
}
