using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Transactions.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Admin.Transactions.Queries.GetAdminTransactions;

/// <summary>
/// Handler xử lý truy vấn danh sách giao dịch Ký quỹ Escrow và Sổ cái giải ngân Payout Ledger cho Admin
/// Đáp ứng yêu cầu SCRUM-333 / SCRUM-334 (BE-11.1.1)
/// </summary>
public class GetAdminTransactionsQueryHandler : IRequestHandler<GetAdminTransactionsQuery, ApiResponse<AdminTransactionsResponseDto>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly TimeSpan _payoutRetryInterval;

    public GetAdminTransactionsQueryHandler(ITicketShieldDbContext dbContext, IPayoutRetrySchedule? payoutRetrySchedule = null)
    {
        _dbContext = dbContext;
        _payoutRetryInterval = (payoutRetrySchedule ?? new DefaultPayoutRetrySchedule()).RetryInterval;
    }

    public async Task<ApiResponse<AdminTransactionsResponseDto>> Handle(GetAdminTransactionsQuery request, CancellationToken cancellationToken)
    {
        var page = request.Page > 0 ? request.Page : 1;
        var size = request.Size > 0 ? request.Size : 20;

        // 1. Every filter the table applies. The summary cards and the table read the same rows (SCRUM-394).
        //    The tab counts read every filter except the tab itself, so switching tabs does not move them.
        var unstaged = ApplyFilters(_dbContext.EscrowTransactions.AsNoTracking(), request);
        var query = request.Stage.HasValue ? unstaged.Where(MoneyStages.Filter(request.Stage.Value)) : unstaged;

        var stageRows = await unstaged
            .Select(e => new { e.Status, PayoutStatus = e.PayoutTransaction != null ? (PayoutStatus?)e.PayoutTransaction.Status : null })
            .ToListAsync(cancellationToken);
        var stageCounts = Enum.GetValues<MoneyStage>().ToDictionary(stage => stage.ToString(), _ => 0);
        foreach (var row in stageRows)
        {
            stageCounts[MoneyStages.Of(row.Status, row.PayoutStatus).ToString()]++;
        }

        // 2. Summary cards over the filtered rows, across all pages. The money of each order is split the same
        //    way as on the Admin Dashboard, so Inflow = Held in escrow + Paid out + Refunded + Net revenue.
        var totals = OrderMoney.Sum(await query.Select(OrderMoney.Columns).ToListAsync(cancellationToken));

        var totalDisputedCount = await query
            .CountAsync(e => e.Status == EscrowStatus.Disputed, cancellationToken);

        var totalCount = await query.CountAsync(cancellationToken);

        // 3. Load the requested page with everything the table and the detail drawer show, newest first.
        var items = await query
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .Include(e => e.Buyer)
            .Include(e => e.Seller)
            .Include(e => e.PayoutTransaction)
            .Include(e => e.Dispute)
            .OrderByDescending(e => e.CreatedAt)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(cancellationToken);

        // 4. Map DTO. The money of each row is split like the summary cards, so the rows add up to them.
        var dtos = items.Select(e =>
        {
            var money = OrderMoney.Split(e);
            return new AdminTransactionDto
            {
                EscrowId = e.Id,
                ListingId = e.ListingId,
                BundleId = e.BundleId,
                EventId = e.Listing?.EventId ?? Guid.Empty,
                EventName = e.Listing?.Event?.Name ?? string.Empty,
                OriginalTicketCode = e.Listing?.OriginalTicketCode ?? string.Empty,
                NewTicketCode = e.NewTicketCode,
                BuyerId = e.BuyerId,
                BuyerName = e.Buyer?.FullName ?? string.Empty,
                BuyerEmail = e.Buyer?.Email ?? string.Empty,
                BuyerPhone = e.Buyer?.PhoneNumber,
                RecipientName = e.RecipientName,
                RecipientEmail = e.RecipientEmail,
                RecipientPhone = !string.IsNullOrWhiteSpace(e.RecipientPhone) ? e.RecipientPhone : e.Buyer?.PhoneNumber,
                SellerId = e.SellerId,
                SellerName = e.Seller?.FullName ?? string.Empty,
                SellerEmail = e.Seller?.Email ?? string.Empty,
                SellerPhone = e.Seller?.PhoneNumber,
                OriginalTicketPrice = e.OriginalTicketPrice,
                BuyerFee = e.BuyerFee,
                SellerFee = e.SellerFee,
                TotalBuyerPaid = e.TotalBuyerPaid,
                NetSellerPayout = e.NetSellerPayout,
                MoneyIn = money.In,
                MoneyPaidOut = money.PaidOut,
                MoneyRefunded = money.Refunded,
                MoneyHeld = money.Held,
                MoneyRevenue = money.Revenue,
                PaymentReference = e.PaymentReference,
                BankTransactionReference = e.BankTransactionReference,
                IsSimulated = e.BankTransactionReference != null && e.BankTransactionReference.StartsWith("SIM_"),
                Status = e.Status,
                InSettlementBuffer = e.InSettlementBuffer,
                TransferredAt = e.TransferredAt,
                UnlockAt = e.UnlockAt,
                DisputeDeadline = e.DisputeDeadline,
                DisputeWaived = e.DisputeWaived,
                DisputeWaivedAt = e.DisputeWaivedAt,
                RefundedAt = e.RefundedAt,
                TransferReviewStartedAt = e.TransferReviewStartedAt,
                TransferReviewDecideAt = e.TransferReviewDecideAt,
                TransferReviewNote = e.TransferReviewNote,
                OrganizerRevokePending = e.OrganizerRevokePending,
                CreatedAt = e.CreatedAt,
                UpdatedAt = e.UpdatedAt,
                PayoutId = e.PayoutTransaction?.Id,
                PayoutCode = e.PayoutTransaction?.PayoutCode,
                PayoutStatus = e.PayoutTransaction?.Status,
                PayoutAmount = e.PayoutTransaction?.Amount,
                RecipientBankCode = e.PayoutTransaction?.RecipientBankCode,
                RecipientAccountNumber = e.PayoutTransaction?.RecipientAccountNumber,
                RecipientAccountName = e.PayoutTransaction?.RecipientAccountName,
                BankReferenceCode = e.PayoutTransaction?.BankReferenceCode,
                PayoutProcessedAt = e.PayoutTransaction?.ProcessedAt,
                PayoutErrorMessage = e.PayoutTransaction?.LastErrorMessage,
                PayoutRetryCount = e.PayoutTransaction?.RetryCount ?? 0,
                DisputeId = e.Dispute?.Id,
                DisputeStatus = e.Dispute?.Status,
                DisputeRefundAmount = e.Dispute?.Resolution == DisputeResolution.RefundBuyer ? e.Dispute.RefundAmount : null,
                Stage = MoneyStages.Of(e.Status, e.PayoutTransaction?.Status),
                DisputeAutoDecideAt = e.Dispute != null && e.Dispute.Status == DisputeStatus.Open
                    ? e.Dispute.CreatedAt.Add(DisputeAutoResolution.DecideAfter)
                    : null,
                PayoutNextRetryAt = e.PayoutTransaction?.Status == PayoutStatus.Failed
                    ? e.PayoutTransaction.UpdatedAt.Add(_payoutRetryInterval)
                    : null
            };
        }).ToList();

        var paginatedList = new PaginatedList<AdminTransactionDto>(dtos, totalCount, page, size);

        var result = new AdminTransactionsResponseDto
        {
            Transactions = paginatedList,
            StageCounts = stageCounts,
            Summary = new AdminTransactionsSummaryDto
            {
                TotalInflowAmount = totals.Inflow,
                TotalNetRevenue = totals.NetRevenue,
                TotalEscrowLockedAmount = totals.Held,
                TotalLockedCount = totals.OpenCount,
                TotalPayoutCompletedAmount = totals.PaidOut,
                TotalRefundedAmount = totals.Refunded,
                TotalDisputedCount = totalDisputedCount,
                TotalUnmatchedMoney = (await TicketShield.Application.Features.IncomingTransfers.IncomingMoney.TotalsAsync(_dbContext, cancellationToken)).Unmatched
            }
        };

        return ApiResponse<AdminTransactionsResponseDto>.SuccessResponse(result, "Admin escrow transactions and payout ledger retrieved successfully.");
    }

    private static IQueryable<EscrowTransaction> ApplyFilters(IQueryable<EscrowTransaction> query, GetAdminTransactionsQuery request)
    {
        if (request.EventId.HasValue)
        {
            query = query.Where(e => e.Listing != null && e.Listing.EventId == request.EventId.Value);
        }

        // Lọc theo trạng thái Escrow
        if (request.Status.HasValue)
        {
            query = query.Where(e => e.Status == request.Status.Value);
        }

        // Lọc theo trạng thái giải ngân Payout
        if (request.PayoutStatus.HasValue)
        {
            query = query.Where(e => e.PayoutTransaction != null && e.PayoutTransaction.Status == request.PayoutStatus.Value);
        }

        // Lọc theo cờ đệm an toàn (Settlement Buffer)
        if (request.InSettlementBufferOnly.HasValue && request.InSettlementBufferOnly.Value)
        {
            query = query.Where(e => e.InSettlementBuffer);
        }

        // Lọc theo khoảng ngày tạo (chuẩn hóa về UTC phòng thủ múi giờ)
        if (request.FromDate.HasValue)
        {
            var fromUtc = request.FromDate.Value.ToUniversalTime();
            query = query.Where(e => e.CreatedAt >= fromUtc);
        }

        if (request.ToDate.HasValue)
        {
            var toUtc = request.ToDate.Value.ToUniversalTime();
            query = query.Where(e => e.CreatedAt <= toUtc);
        }

        // Tìm kiếm từ khóa
        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var kw = request.Keyword.Trim().ToLower();
            query = query.Where(e =>
                (e.PaymentReference != null && e.PaymentReference.ToLower().Contains(kw)) ||
                (e.BankTransactionReference != null && e.BankTransactionReference.ToLower().Contains(kw)) ||
                (e.NewTicketCode != null && e.NewTicketCode.ToLower().Contains(kw)) ||
                (e.Listing != null && e.Listing.OriginalTicketCode.ToLower().Contains(kw)) ||
                (e.Listing != null && e.Listing.Event != null && e.Listing.Event.Name.ToLower().Contains(kw)) ||
                (e.Buyer != null && (e.Buyer.FullName.ToLower().Contains(kw) || e.Buyer.Email.ToLower().Contains(kw))) ||
                (e.Seller != null && (e.Seller.FullName.ToLower().Contains(kw) || e.Seller.Email.ToLower().Contains(kw))) ||
                (e.PayoutTransaction != null && e.PayoutTransaction.PayoutCode.ToLower().Contains(kw)));
        }

        return query;
    }
}
