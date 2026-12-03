using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.IncomingTransfers.Queries;

/// <summary>Admin "Unmatched money" page: ledger rows that are not a plain exact payment of one order.</summary>
public class GetIncomingTransfersQuery : IRequest<ApiResponse<IncomingTransfersResponseDto>>
{
    /// <summary>One status only (Unmatched, Duplicate, ...). Empty: everything except plain Matched rows.</summary>
    public string? Status { get; set; }
    public int Take { get; set; } = 200;
}

public class IncomingTransferDto
{
    public Guid Id { get; set; }
    public string BankReference { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset? TransactionDate { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string? PaymentReference { get; set; }
    public Guid? EscrowId { get; set; }
    public string MatchStatus { get; set; } = string.Empty;
    public string? Resolution { get; set; }
    public decimal RefundAmount { get; set; }
    public string RefundStatus { get; set; } = string.Empty;
    public DateTimeOffset? RefundedAt { get; set; }
    public string? LastVerificationError { get; set; }
    public bool IsSimulated { get; set; }
    /// <summary>Unmatched rows: until when an admin can still match it before it goes back to the sender.</summary>
    public DateTimeOffset? MatchDeadline { get; set; }
    public bool CanMatch { get; set; }
}

public class IncomingTransfersResponseDto
{
    public List<IncomingTransferDto> Items { get; set; } = new();
    /// <summary>Unmatched money = WaitingForMatch + ReturnPending (same as the dashboard card).</summary>
    public decimal TotalUnmatchedMoney { get; set; }
    public decimal WaitingForMatch { get; set; }
    public decimal ReturnPending { get; set; }
}

public class GetIncomingTransfersQueryHandler(ITicketShieldDbContext db) : IRequestHandler<GetIncomingTransfersQuery, ApiResponse<IncomingTransfersResponseDto>>
{
    public async Task<ApiResponse<IncomingTransfersResponseDto>> Handle(GetIncomingTransfersQuery request, CancellationToken cancellationToken)
    {
        var query = db.IncomingTransfers.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(request.Status) && Enum.TryParse<IncomingTransferStatus>(request.Status, true, out var status))
        {
            query = query.Where(t => t.MatchStatus == status);
        }
        else
        {
            query = query.Where(t => t.MatchStatus != IncomingTransferStatus.Matched);
        }

        var rows = await query.OrderByDescending(t => t.CreatedAt).Take(Math.Clamp(request.Take, 1, 1000)).ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var totals = await IncomingMoney.TotalsAsync(db, cancellationToken);
        return ApiResponse<IncomingTransfersResponseDto>.SuccessResponse(new IncomingTransfersResponseDto
        {
            TotalUnmatchedMoney = totals.Unmatched,
            WaitingForMatch = totals.WaitingForMatch,
            ReturnPending = totals.ReturnPending,
            Items = rows.Select(t =>
            {
                var deadline = t.MatchStatus == IncomingTransferStatus.Unmatched
                    ? t.CreatedAt + IncomingTransferRules.UnmatchedReturnAfter
                    : (DateTimeOffset?)null;
                return new IncomingTransferDto
                {
                    Id = t.Id,
                    BankReference = t.BankReference,
                    Amount = t.Amount,
                    Content = t.Content,
                    TransactionDate = t.TransactionDate,
                    ReceivedAt = t.CreatedAt,
                    PaymentReference = t.PaymentReference,
                    EscrowId = t.EscrowId,
                    MatchStatus = t.MatchStatus.ToString(),
                    Resolution = t.Resolution,
                    RefundAmount = t.RefundAmount,
                    RefundStatus = t.RefundStatus.ToString(),
                    RefundedAt = t.RefundedAt,
                    LastVerificationError = t.LastVerificationError,
                    IsSimulated = t.IsSimulated,
                    MatchDeadline = deadline,
                    CanMatch = IncomingTransferRules.CanMatch(t, now)
                };
            }).ToList()
        }, "Incoming transfers retrieved.");
    }
}
