using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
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

    public CreateDisputeCommandHandler(ITicketShieldDbContext db, ICurrentUserService? currentUser = null)
    {
        _db = db;
        _currentUser = currentUser;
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
        var requestedCode = string.IsNullOrWhiteSpace(request.TicketCode) ? null : request.TicketCode.Trim();
        string? targetTicketCode = null;
        if (requestedCode != null || request.ListingId.HasValue)
        {
            var listings = await DisputeTicketScope.LoadListingsAsync(_db, escrow, cancellationToken);
            var predecessors = await DisputeTicketScope.LoadPredecessorsAsync(_db, escrow, issuedCodes, cancellationToken);
            targetTicketCode = DisputeTicketScope.ResolveIssuedCode(
                requestedCode, request.ListingId, issuedCodes, listings, predecessors);
            if (targetTicketCode == null)
            {
                throw new BusinessRuleViolationException("The specified ticket does not belong to this transaction.");
            }
        }

        var codesToCheck = targetTicketCode != null ? new[] { targetTicketCode } : issuedCodes;
        var legacyTicketId = targetTicketCode == null && issuedCodes.Length == 0
            ? escrow.Listing?.TicketId
            : null;
        var usedCode = await _db.Tickets.AsNoTracking()
            .Where(ticket => ticket.Status == TicketStatus.Used &&
                ((ticket.CurrentOwnerId == buyerId && codesToCheck.Contains(ticket.TicketCode)) ||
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
        var dispute = new Dispute
        {
            Id = disputeId,
            EscrowId = escrow.Id,
            BuyerId = buyerId,
            DisputeCode = $"DP-{disputeId.ToString("N")[..8].ToUpperInvariant()}",
            ReasonCode = request.ReasonCode,
            Description = request.Reason.Trim(),
            DisputedTicketCode = targetTicketCode,
            Status = DisputeStatus.Open,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await _db.EscrowTransactions
            .Where(row => row.Id == escrow.Id && row.Status == EscrowStatus.Locked && !row.DisputeWaived)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, EscrowStatus.Disputed)
                    .SetProperty(row => row.InSettlementBuffer, false)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);

        if (updated != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new DisputeDeadlineExpiredException();
        }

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
}
