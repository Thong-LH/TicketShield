using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Commands.SimulatePaymentSuccess;

public class SimulatePaymentSuccessCommandHandler : IRequestHandler<SimulatePaymentSuccessCommand, ApiResponse<ProcessSePayWebhookResponse>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly IMediator _mediator;
    private readonly ICurrentUserService? _currentUser;

    public SimulatePaymentSuccessCommandHandler(ITicketShieldDbContext dbContext, IMediator mediator, ICurrentUserService? currentUser = null)
    {
        _dbContext = dbContext;
        _mediator = mediator;
        _currentUser = currentUser;
    }

    public async Task<ApiResponse<ProcessSePayWebhookResponse>> Handle(SimulatePaymentSuccessCommand request, CancellationToken cancellationToken)
    {
        // FIX Lỗi 27: EscrowTransaction chỉ lưu ListingId của vé đại diện đầu tiên trong Combo.
        // Khi dev thử nghiệm bấm simulate cho vé con thứ 2/3/4, cần tìm theo BundleId.
        var currentUserId = _currentUser?.UserId;
        var escrow = await _dbContext.EscrowTransactions
            .AsNoTracking()
            .Where(e => e.Status == EscrowStatus.Pending &&
                        (e.ListingId == request.ListingId
                         || e.EscrowListings.Any(etl => etl.ListingId == request.ListingId)
                         || e.BundleId == _dbContext.ResaleListings
                             .Where(l => l.Id == request.ListingId)
                             .Select(l => (Guid?)l.BundleId)
                             .FirstOrDefault()))
            .OrderByDescending(e => currentUserId.HasValue && e.BuyerId == currentUserId.Value ? 1 : 0)
            .ThenByDescending(e => (e.ListingId == request.ListingId || e.EscrowListings.Any(etl => etl.ListingId == request.ListingId)) ? 1 : 0)
            .ThenByDescending(e => e.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (escrow == null || string.IsNullOrWhiteSpace(escrow.PaymentReference))
        {
            throw new BadRequestException("No pending payment reservation session found for this ticket.");
        }

        // D11: only the buyer holding this order can pretend to pay for it.
        if (_currentUser?.UserId is not { } userId || userId != escrow.BuyerId)
        {
            throw new ForbiddenAccessException("Only the buyer holding this ticket can simulate its payment.");
        }

        var payload = new SePayWebhookRequest
        {
            Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Gateway = "DEV_MOCK_SEPAY",
            // SePay sends Vietnam local time.
            TransactionDate = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd HH:mm:ss"),
            AccountNumber = "TICKETSHIELD_ESCROW",
            Content = escrow.PaymentReference,
            TransferType = "in",
            TransferAmount = escrow.TotalBuyerPaid,
            Accumulated = escrow.TotalBuyerPaid,
            ReferenceCode = $"SIM_{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            Description = $"Simulated successful payment for reference {escrow.PaymentReference}"
        };

        // Flagged as simulated: not checked with SePay (D15), marked on the ledger and in the admin figures.
        return await _mediator.Send(new ProcessSePayWebhookCommand(payload) { IsSimulated = true }, cancellationToken);
    }
}
