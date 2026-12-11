using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Queries.GetPaymentStatus;

public sealed class GetPaymentStatusQueryHandler : IRequestHandler<GetPaymentStatusQuery, ApiResponse<GetPaymentStatusDto>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;

    public GetPaymentStatusQueryHandler(
        ITicketShieldDbContext dbContext,
        ICurrentUserService? currentUserService = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
    }

    public async Task<ApiResponse<GetPaymentStatusDto>> Handle(GetPaymentStatusQuery request, CancellationToken cancellationToken)
    {
        var buyerId = _currentUserService?.UserId ?? Guid.Empty;
        if (buyerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to view payment status.");
        }

        var orders = BundleHoldScope.OrdersForListings(_dbContext, [request.ListingId]).AsNoTracking();
        var dto = await orders
            .Where(e => e.BuyerId == buyerId)
            .OrderByDescending(e => e.EscrowListings.Any(link => link.ListingId == request.ListingId) || e.ListingId == request.ListingId)
            .ThenByDescending(e => e.CreatedAt)
            .Select(e => new GetPaymentStatusDto
            {
                ListingId = request.ListingId,
                EscrowId = e.Id,
                ListingStatus = _dbContext.ResaleListings.Where(l => l.Id == request.ListingId)
                    .Select(l => l.ListingStatus).First().ToString(),
                EscrowStatus = e.Status.ToString(),
                PaymentReference = e.PaymentReference,
                UnlockAt = e.UnlockAt,
                InSettlementBuffer = e.InSettlementBuffer,
                PaymentReceived = e.BankTransactionReference != null,
                RefundRequired = e.Status == EscrowStatus.RefundQueued,
                StatusMessage = e.Status == EscrowStatus.RefundQueued
                    ? "Payment received — refund required. Ticket ownership could not be transferred; the full payment is queued for refund."
                    : e.Status == EscrowStatus.TransferNeedsReview
                        ? "Payment received — confirming the ticket transfer with the organizer (up to 30 minutes). If it cannot be confirmed you get a full refund."
                        : e.Status == EscrowStatus.Locked
                            ? "Payment confirmed. Ticket ownership was transferred successfully."
                            : "Waiting for bank transfer confirmation."
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (dto == null)
        {
            // Phân biệt 403 vs 404: kiểm tra listing có escrow của người khác không
            var hasOtherEscrow = await orders.AnyAsync(cancellationToken);

            if (hasOtherEscrow)
            {
                throw new ForbiddenAccessException("You do not have permission to view the payment status of this transaction.");
            }

            var listingExists = await _dbContext.ResaleListings
                .AsNoTracking()
                .AnyAsync(l => l.Id == request.ListingId, cancellationToken);

            if (!listingExists)
            {
                throw new NotFoundException("Ticket listing", request.ListingId);
            }

            throw new NotFoundException("Escrow transaction", request.ListingId);
        }

        return ApiResponse<GetPaymentStatusDto>.SuccessResponse(dto, "Payment status retrieved successfully.");
    }
}
