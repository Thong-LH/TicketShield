using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Disputes.Commands.CreateDispute;

public class CreateDisputeCommandHandler : IRequestHandler<CreateDisputeCommand, ApiResponse<CreateDisputeResponse>>
{
    private readonly ITicketShieldDbContext _db;
    private readonly ICurrentUserService? _currentUser;
    private readonly IEscrowPayoutSettler? _settler;
    private readonly ILogger<CreateDisputeCommandHandler>? _logger;

    public CreateDisputeCommandHandler(
        ITicketShieldDbContext db,
        ICurrentUserService? currentUser = null,
        IEscrowPayoutSettler? settler = null,
        ILogger<CreateDisputeCommandHandler>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _settler = settler;
        _logger = logger;
    }

    public async Task<ApiResponse<CreateDisputeResponse>> Handle(CreateDisputeCommand request, CancellationToken cancellationToken)
    {
        var buyerId = _currentUser?.UserId ?? Guid.Empty;
        if (buyerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be logged in to file a dispute.");
        }

        var escrow = await _db.EscrowTransactions
            .AsNoTracking()
            .Include(row => row.Listing)
            .FirstOrDefaultAsync(row => row.Id == request.EscrowId, cancellationToken);
        if (escrow == null)
        {
            throw new NotFoundException("Escrow transaction", request.EscrowId);
        }

        if (escrow.BuyerId != buyerId)
        {
            throw new ForbiddenAccessException("You do not have permission to file a dispute for this transaction.");
        }

        if (escrow.DisputeWaived)
        {
            throw new BusinessRuleViolationException("This ticket has already been relisted for resale; dispute rights have been waived.");
        }

        // BE-11.3.1 (SCRUM-343 / SCRUM-344): Enforce Dispute Prevention on Used Gate Tickets
        // Kiểm tra nếu vé liên kết với giao dịch đã qua cổng soát vé (TicketStatus.Used) thì từ chối khiếu nại
        var orderCodes = ComboOrderSplitter.SplitCodes(escrow.NewTicketCode);
        var requestedCodes = (request.TicketCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var foreignCode = requestedCodes.FirstOrDefault(code => !orderCodes.Contains(code, StringComparer.OrdinalIgnoreCase));
        if (foreignCode != null)
        {
            throw new BusinessRuleViolationException($"Ticket [{foreignCode}] does not belong to this order.");
        }

        // Chỉ khiếu nại một phần combo: vé đã quét của phần còn lại không cản, và phần đó vẫn giải ngân như thường.
        var isPartial = requestedCodes.Count > 0 && requestedCodes.Count < orderCodes.Count;
        var ticketTokens = isPartial
            ? orderCodes.Where(code => requestedCodes.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList()
            : orderCodes.ToList();

        if (ticketTokens.Count == 0 && escrow.Listing != null && !string.IsNullOrWhiteSpace(escrow.Listing.OriginalTicketCode))
        {
            ticketTokens.Add(escrow.Listing.OriginalTicketCode.Trim());
        }

        var isTicketUsed = false;
        string? usedCode = null;

        if (!isPartial && escrow.Listing != null && escrow.Listing.TicketId != Guid.Empty)
        {
            var listingTicket = await _db.Tickets
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == escrow.Listing.TicketId && t.Status == TicketStatus.Used, cancellationToken);
            if (listingTicket != null)
            {
                isTicketUsed = true;
                usedCode = listingTicket.TicketCode;
            }
        }

        if (!isTicketUsed && ticketTokens.Count > 0)
        {
            var matchedTicket = await _db.Tickets
                .AsNoTracking()
                .FirstOrDefaultAsync(t => ticketTokens.Contains(t.TicketCode) && t.Status == TicketStatus.Used, cancellationToken);
            if (matchedTicket != null)
            {
                isTicketUsed = true;
                usedCode = matchedTicket.TicketCode;
            }
        }

        if (isTicketUsed)
        {
            var codeDetail = !string.IsNullOrWhiteSpace(usedCode) ? $" [{usedCode}]" : "";
            throw new BusinessRuleViolationException($"Ticket{codeDetail} has already been scanned at venue entrance (used); cannot file dispute.");
        }

        var buyer = await _db.ShadowUsers.FirstOrDefaultAsync(u => u.Id == buyerId, cancellationToken);
        if (buyer == null)
        {
            buyer = new ShadowUser { Id = buyerId };
            _db.ShadowUsers.Add(buyer);
        }

        if (!PayoutAccountRules.IsPresent(buyer.PayoutAccountNumber))
        {
            await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, buyer, cancellationToken);
        }

        if (!PayoutAccountRules.IsPresent(buyer.PayoutAccountNumber))
        {
            throw new BusinessRuleViolationException("You need to link a bank account before reporting an issue to receive refunds.");
        }

        var now = DateTimeOffset.UtcNow;
        var disputeId = Guid.NewGuid();
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        Guid? frozenEscrowId = isPartial
            ? (await ComboOrderSplitter.TrySplitAsync(_db, escrow, ticketTokens, now, cancellationToken))?.Id
            : await TryFreezeOrderAsync(escrow.Id, now, cancellationToken) ? escrow.Id : null;
        if (frozenEscrowId is not { } disputedEscrowId)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new DisputeDeadlineExpiredException();
        }

        var dispute = new Dispute
        {
            Id = disputeId,
            EscrowId = disputedEscrowId,
            BuyerId = buyerId,
            DisputeCode = $"DP-{disputeId.ToString("N")[..8].ToUpperInvariant()}",
            ReasonCode = request.ReasonCode,
            Description = request.Reason.Trim(),
            Status = DisputeStatus.Open,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Disputes.Add(dispute);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(DisputeHarvestRequested),
            Payload = JsonSerializer.Serialize(new DisputeHarvestRequested { DisputeId = dispute.Id }),
            CreatedAt = now,
            UpdatedAt = now
        });
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }

        if (isPartial)
        {
            await TrySettleScannedRestAsync(escrow, ticketTokens, cancellationToken);
        }

        return ApiResponse<CreateDisputeResponse>.SuccessResponse(
            new CreateDisputeResponse
            {
                DisputeId = dispute.Id,
                DisputeCode = dispute.DisputeCode,
                CreatedAt = dispute.CreatedAt
            },
            "Dispute has been recorded successfully.");
    }

    private async Task<bool> TryFreezeOrderAsync(Guid escrowId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var updated = await _db.EscrowTransactions
            .Where(row => row.Id == escrowId && row.Status == EscrowStatus.Locked && !row.DisputeWaived)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, EscrowStatus.Disputed)
                    .SetProperty(row => row.InSettlementBuffer, false)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);
        return updated == 1;
    }

    /// <summary>
    /// Phần còn lại của combo giải ngân như vé đơn: đã quét hết thì trả ngay, chưa thì vẫn chờ quét hoặc hết 24h.
    /// Trả lỗi thì worker giải ngân tự làm lại khi hết 24h, khiếu nại vừa ghi vẫn giữ nguyên.
    /// </summary>
    private async Task TrySettleScannedRestAsync(
        EscrowTransaction order, IReadOnlyCollection<string> disputedCodes, CancellationToken cancellationToken)
    {
        if (_settler == null)
        {
            return;
        }

        try
        {
            var restCodes = ComboOrderSplitter.SplitCodes(order.NewTicketCode)
                .Where(code => !disputedCodes.Contains(code, StringComparer.OrdinalIgnoreCase))
                .ToList();
            var scanned = await _db.Tickets.AsNoTracking()
                .CountAsync(t => restCodes.Contains(t.TicketCode) && t.Status == TicketStatus.Used, cancellationToken);
            if (scanned == restCodes.Count)
            {
                await _settler.TrySettleAsync(order.Id, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not release the scanned part of order {EscrowId} after a per-ticket dispute.", order.Id);
        }
    }
}
