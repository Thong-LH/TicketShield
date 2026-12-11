using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.IncomingTransfers;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Admin.Attention;

/// <summary>
/// The "Needs attention" block of the admin Dashboard: every kind of money that is waiting on something right now,
/// how much, and when the system acts on its own (BR-G07: every held amount has a deadline and a default action).
/// Only kinds with at least one item are returned.
/// </summary>
public sealed record GetAdminAttentionQuery : IRequest<ApiResponse<AdminAttentionDto>>;

public sealed class AdminAttentionDto
{
    public List<AdminAttentionItemDto> Items { get; set; } = new();
}

public sealed class AdminAttentionItemDto
{
    /// <summary>disputes, unmatchedMoney, unverifiedMoney, payoutRetry, transferReview, refunds, missingPayoutAccount.</summary>
    public string Key { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal Amount { get; set; }
    /// <summary>The earliest time the system acts on one of them by itself. Null when it acts within a minute or daily.</summary>
    public DateTimeOffset? NextActionAt { get; set; }
}

public sealed class GetAdminAttentionQueryHandler : IRequestHandler<GetAdminAttentionQuery, ApiResponse<AdminAttentionDto>>
{
    private readonly ITicketShieldDbContext _db;
    private readonly TimeSpan _payoutRetryInterval;

    public GetAdminAttentionQueryHandler(ITicketShieldDbContext db, IPayoutRetrySchedule? payoutRetrySchedule = null)
    {
        _db = db;
        _payoutRetryInterval = (payoutRetrySchedule ?? new DefaultPayoutRetrySchedule()).RetryInterval;
    }

    public async Task<ApiResponse<AdminAttentionDto>> Handle(GetAdminAttentionQuery request, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var items = new List<AdminAttentionItemDto>();

        void Add(string key, int count, decimal amount, DateTimeOffset? next)
        {
            if (count > 0)
            {
                items.Add(new AdminAttentionItemDto { Key = key, Count = count, Amount = amount, NextActionAt = next });
            }
        }

        // Disputes: a moderator decides, or the system does 72 hours after opening (BR-D06).
        var disputes = await _db.Disputes.AsNoTracking()
            .Where(d => d.Status == DisputeStatus.Open || d.Status == DisputeStatus.UnderReview)
            .Select(d => new { d.Status, d.CreatedAt, d.Escrow.TotalBuyerPaid })
            .ToListAsync(ct);
        var firstOpen = disputes.Where(d => d.Status == DisputeStatus.Open).Select(d => (DateTimeOffset?)d.CreatedAt).Min();
        Add("disputes", disputes.Count, disputes.Sum(d => d.TotalBuyerPaid), firstOpen?.Add(DisputeAutoResolution.DecideAfter));

        // Money with no order: an admin matches it, or it goes back to the sender after 72 hours (BR-E07).
        var unmatched = await _db.IncomingTransfers.AsNoTracking()
            .Where(t => t.MatchStatus == IncomingTransferStatus.Unmatched && t.RefundStatus == IncomingRefundStatus.None)
            .Select(t => new { t.Amount, t.CreatedAt })
            .ToListAsync(ct);
        Add("unmatchedMoney", unmatched.Count, unmatched.Sum(t => t.Amount),
            unmatched.Select(t => (DateTimeOffset?)t.CreatedAt).Min()?.Add(IncomingTransferRules.UnmatchedReturnAfter));

        // Money SePay could not confirm yet: asked again before it is used.
        var unverified = await _db.IncomingTransfers.AsNoTracking()
            .Where(t => t.MatchStatus == IncomingTransferStatus.PendingVerification && t.RefundStatus == IncomingRefundStatus.None)
            .Select(t => new { t.Amount, t.NextVerificationAt })
            .ToListAsync(ct);
        Add("unverifiedMoney", unverified.Count, unverified.Sum(t => t.Amount), unverified.Select(t => t.NextVerificationAt).Min());

        // Failed payouts: asked for again every interval, forever (BR-E06). Same rows the retry worker reads.
        var failed = await _db.PayoutTransactions.AsNoTracking()
            .Where(p => p.Status == PayoutStatus.Failed && p.Escrow.Status == EscrowStatus.Locked)
            .Select(p => new { p.Amount, p.UpdatedAt })
            .ToListAsync(ct);
        Add("payoutRetry", failed.Count, failed.Sum(p => p.Amount),
            failed.Select(p => (DateTimeOffset?)p.UpdatedAt).Min()?.Add(_payoutRetryInterval));

        // Transfers the organizer has not confirmed: asked every minute, refunded in full at the deadline (BR-E08).
        var review = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Status == EscrowStatus.TransferNeedsReview)
            .Select(e => new { e.TotalBuyerPaid, e.TransferReviewDecideAt })
            .ToListAsync(ct);
        Add("transferReview", review.Count, review.Sum(e => e.TotalBuyerPaid), review.Select(e => e.TransferReviewDecideAt).Min());

        // Refunds on their way to buyers and senders (orders and incoming money), sent within a minute (BR-D03).
        var orderRefunds = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Status == EscrowStatus.RefundQueued)
            .Select(e => new
            {
                e.TotalBuyerPaid,
                Approved = e.Dispute != null && e.Dispute.Resolution == DisputeResolution.RefundBuyer ? (decimal?)e.Dispute.RefundAmount : null
            })
            .ToListAsync(ct);
        var moneyReturns = await _db.IncomingTransfers.AsNoTracking()
            .Where(t => t.RefundStatus == IncomingRefundStatus.Queued)
            .Select(t => t.RefundAmount)
            .ToListAsync(ct);
        Add("refunds", orderRefunds.Count + moneyReturns.Count,
            orderRefunds.Sum(e => e.Approved ?? e.TotalBuyerPaid) + moneyReturns.Sum(), null);

        // Due payouts whose seller has no bank account: the seller is reminded every day (BR-G07, D16).
        var noAccount = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Status == EscrowStatus.Locked && e.InSettlementBuffer &&
                        e.UnlockAt.HasValue && e.UnlockAt.Value <= now &&
                        (e.Seller.PayoutAccountNumber == null || e.Seller.PayoutAccountNumber.Trim() == ""))
            .Select(e => e.NetSellerPayout)
            .ToListAsync(ct);
        Add("missingPayoutAccount", noAccount.Count, noAccount.Sum(), null);

        var failedEmailCount = await _db.EmailDeliveryRecords.AsNoTracking()
            .CountAsync(r => r.Status == EmailDeliveryStatus.Failed || r.Status == EmailDeliveryStatus.Exhausted, ct);
        Add("failedEmails", failedEmailCount, 0m, null);

        var openSupportCount = await _db.SupportRequests.AsNoTracking()
            .CountAsync(r => r.Status == SupportRequestStatus.Open
                          || r.Status == SupportRequestStatus.InProgress
                          || r.Status == SupportRequestStatus.EscalatedToAdmin, ct);
        Add("openSupportRequests", openSupportCount, 0m, null);

        return ApiResponse<AdminAttentionDto>.SuccessResponse(new AdminAttentionDto { Items = items }, "Admin attention items retrieved successfully.");
    }
}
