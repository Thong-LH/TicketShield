using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Payouts.Queries.GetMyPayouts;

public class GetMyPayoutsQueryHandler : IRequestHandler<GetMyPayoutsQuery, ApiResponse<List<MyPayoutDto>>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;

    public GetMyPayoutsQueryHandler(ITicketShieldDbContext dbContext, ICurrentUserService? currentUserService = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
    }

    public async Task<ApiResponse<List<MyPayoutDto>>> Handle(GetMyPayoutsQuery request, CancellationToken cancellationToken)
    {
        var sellerId = _currentUserService?.UserId ?? Guid.Empty;
        if (sellerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to view payout history.");
        }

        var payouts = await _dbContext.PayoutTransactions
            .AsNoTracking()
            .Where(payout => payout.SellerId == sellerId)
            .OrderByDescending(payout => payout.CreatedAt)
            .Select(payout => new MyPayoutDto
            {
                PayoutId = payout.Id,
                PayoutCode = payout.PayoutCode,
                EscrowId = payout.EscrowId,
                EscrowStatus = payout.Escrow.Status.ToString(),
                UnlockAt = payout.Escrow.UnlockAt,
                EventName = payout.Escrow.Listing.Event.Name,
                OriginalTicketCode = payout.Escrow.Listing.OriginalTicketCode,
                TicketCodes = payout.Escrow.EscrowListings
                    .Select(link => link.Listing.OriginalTicketCode)
                    .OrderBy(code => code)
                    .ToList(),
                Amount = payout.Amount,
                Status = payout.Status.ToString(),
                RecipientBankCode = payout.RecipientBankCode,
                RecipientAccountNumber = payout.RecipientAccountNumber,
                RecipientAccountName = payout.RecipientAccountName,
                BankReferenceCode = payout.BankReferenceCode,
                RetryCount = payout.RetryCount,
                LastErrorMessage = payout.LastErrorMessage,
                ProcessedAt = payout.ProcessedAt,
                CreatedAt = payout.CreatedAt
            })
            .ToListAsync(cancellationToken);
        foreach (var payout in payouts.Where(p => p.TicketCodes.Count == 0 && !string.IsNullOrWhiteSpace(p.OriginalTicketCode)))
        {
            payout.TicketCodes.Add(payout.OriginalTicketCode);
        }

        return ApiResponse<List<MyPayoutDto>>.SuccessResponse(payouts, "Payout history retrieved successfully.");
    }
}
