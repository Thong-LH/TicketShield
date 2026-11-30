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

        var issuedCodes = DisputeTicketScope.IssuedCodes(escrow);
        var rawRequestedCodes = (request.TicketCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .ToList();
        if (!string.IsNullOrWhiteSpace(request.TicketCode))
        {
            rawRequestedCodes.Add(request.TicketCode.Trim());
        }
        rawRequestedCodes = rawRequestedCodes
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var requestedCodes = new List<string>();
        if (rawRequestedCodes.Count > 0 || request.ListingId.HasValue)
        {
            var listings = await DisputeTicketScope.LoadListingsAsync(_db, escrow, cancellationToken);
            var predecessors = await DisputeTicketScope.LoadPredecessorsAsync(_db, escrow, issuedCodes, cancellationToken);

            if (request.ListingId.HasValue)
            {
                var requestedCode = rawRequestedCodes.Count == 1 ? rawRequestedCodes[0] : null;
                var resolved = DisputeTicketScope.ResolveIssuedCode(
                    requestedCode, request.ListingId, issuedCodes, listings, predecessors);
                if (resolved == null)
                {
                    throw new BusinessRuleViolationException("The specified ticket does not belong to this transaction.");
                }
                requestedCodes.Add(resolved);
            }

            foreach (var rawCode in rawRequestedCodes)
            {
                var resolved = DisputeTicketScope.ResolveIssuedCode(
                    rawCode, null, issuedCodes, listings, predecessors);
                if (resolved == null)
                {
                    throw new BusinessRuleViolationException($"Ticket [{rawCode}] does not belong to this transaction.");
                }
                requestedCodes.Add(resolved);
            }
        }

        requestedCodes = requestedCodes
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Chỉ khiếu nại một phần combo: vé đã quét của phần còn lại không cản, và phần đó vẫn giải ngân như thường.
        var isPartial = requestedCodes.Count > 0 && requestedCodes.Count < issuedCodes.Length;
        var ticketTokens = isPartial ? requestedCodes : issuedCodes.ToList();
        if (ticketTokens.Count == 0 && escrow.Listing != null && !string.IsNullOrWhiteSpace(escrow.Listing.OriginalTicketCode))
        {
            ticketTokens.Add(escrow.Listing.OriginalTicketCode.Trim());
        }

        var legacyTicketId = !isPartial && issuedCodes.Length == 0
            ? escrow.Listing?.TicketId
            : null;
        var usedCode = await _db.Tickets.AsNoTracking()
            .Where(ticket => ticket.Status == TicketStatus.Used &&
                ((ticket.CurrentOwnerId == buyerId && ticketTokens.Contains(ticket.TicketCode)) ||
                 (legacyTicketId.HasValue && ticket.Id == legacyTicketId.Value)))
            .Select(ticket => ticket.TicketCode)
            .FirstOrDefaultAsync(cancellationToken);
        var isTicketUsed = usedCode != null;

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
        Guid? frozenEscrowId;
        if (isPartial)
        {
            try
            {
                frozenEscrowId = (await ComboOrderSplitter.TrySplitAsync(
                    _db, escrow, ticketTokens, now, cancellationToken))?.Id;
            }
            catch (BusinessRuleViolationException exception) when (
                exception.Message.Contains("cannot be reported separately", StringComparison.OrdinalIgnoreCase))
            {
                // Legacy orders may not have the per-listing link rows needed to split money safely.
                // Keep the older per-ticket dispute model for those orders by freezing the original escrow.
                frozenEscrowId = await TryFreezeOrderAsync(escrow.Id, now, cancellationToken)
                    ? escrow.Id
                    : null;
            }
        }
        else
        {
            frozenEscrowId = await TryFreezeOrderAsync(escrow.Id, now, cancellationToken)
                ? escrow.Id
                : null;
        }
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
            DisputedTicketCode = requestedCodes.Count == 1 ? requestedCodes[0] : null,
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

        if (isPartial && disputedEscrowId != escrow.Id)
        {
            await TrySettleScannedRestAsync(escrow, ticketTokens, cancellationToken);
        }

        return ApiResponse<CreateDisputeResponse>.SuccessResponse(
            new CreateDisputeResponse
            {
                DisputeId = dispute.Id,
                DisputeCode = dispute.DisputeCode,
                CreatedAt = dispute.CreatedAt,
                DisputedTicketCode = dispute.DisputedTicketCode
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
