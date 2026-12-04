using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Application.Features.Disputes.OrganizerReview;
using TicketShield.Contracts.Organizer.V1;

namespace TicketShield.Application.Features.Disputes.Commands.ResolveDispute;

public class ResolveDisputeCommandHandler : IRequestHandler<ResolveDisputeCommand, ApiResponse<ResolveDisputeResponse>>
{
    private readonly ITicketShieldDbContext _db;
    private readonly ICurrentUserService? _currentUser;
    private readonly IOrganizerGateway? _organizerGateway;

    public ResolveDisputeCommandHandler(
        ITicketShieldDbContext db,
        ICurrentUserService? currentUser = null,
        IOrganizerGateway? organizerGateway = null)
    {
        _db = db;
        _organizerGateway = organizerGateway;
        _currentUser = currentUser;
    }

    public async Task<ApiResponse<ResolveDisputeResponse>> Handle(ResolveDisputeCommand request, CancellationToken cancellationToken)
    {
        if (_currentUser is not { IsAuthenticated: true, UserId: { } userId } || userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be logged in to resolve disputes.");
        }

        if (_currentUser.Role is not ("Admin" or "Cskh" or "Moderator"))
        {
            throw new ForbiddenAccessException("You do not have permission to resolve this dispute.");
        }

        return await ResolveAsync(
            request,
            new DisputeResolver(
                userId,
                _currentUser.Email ?? "staff@ticketshield.vn",
                _currentUser.FullName ?? _currentUser.Role ?? "Moderator",
                _currentUser.Role == "Admin" ? UserRole.Admin : UserRole.Moderator,
                IsSystem: false),
            cancellationToken);
    }

    /// <summary>
    /// BR-D06: a dispute nobody decided within 72 hours is decided by the system through the same path
    /// as a staff decision. The decision is recorded as the system's (ResolvedBy = system account,
    /// ResolvedBySystem = true).
    /// </summary>
    public Task<ApiResponse<ResolveDisputeResponse>> ResolveAsSystemAsync(
        Guid disputeId,
        DisputeDecision decision,
        string reason,
        CancellationToken cancellationToken = default)
    {
        return ResolveAsync(
            new ResolveDisputeCommand { DisputeId = disputeId, Decision = decision, Reason = reason },
            new DisputeResolver(
                DisputeAutoResolution.SystemUserId,
                DisputeAutoResolution.SystemEmail,
                DisputeAutoResolution.SystemName,
                UserRole.Admin,
                IsSystem: true),
            cancellationToken);
    }

    private sealed record DisputeResolver(Guid Id, string Email, string FullName, UserRole Role, bool IsSystem);

    private async Task<ApiResponse<ResolveDisputeResponse>> ResolveAsync(
        ResolveDisputeCommand request,
        DisputeResolver resolverInfo,
        CancellationToken cancellationToken)
    {
        var userId = resolverInfo.Id;

        var dispute = await _db.Disputes
            .Include(row => row.Escrow)
                .ThenInclude(escrow => escrow.Listing)
            .Include(row => row.Escrow)
            .ThenInclude(row => row.Seller)
            .Include(row => row.Escrow)
            .ThenInclude(row => row.Buyer)
            .FirstOrDefaultAsync(row => row.Id == request.DisputeId, cancellationToken);
        if (dispute == null)
        {
            throw new NotFoundException("Dispute", request.DisputeId);
        }

        if (dispute.Status != DisputeStatus.Open)
        {
            throw new BusinessRuleViolationException("This dispute has already been resolved.");
        }

        if (!resolverInfo.IsSystem && !OrganizerReviewStatuses.IsValidResponse(dispute.OrganizerReviewStatus))
        {
            throw new BusinessRuleViolationException(
                "Please forward this dispute to the event organizer and wait for their response before submitting a final verdict.");
        }

        var decision = request.Decision ?? throw new BusinessRuleViolationException("Invalid decision.");
        if (decision == DisputeDecision.Approve)
        {
            if (dispute.Escrow.Buyer == null)
            {
                var buyer = await _db.ShadowUsers.FirstOrDefaultAsync(u => u.Id == dispute.Escrow.BuyerId, cancellationToken);
                if (buyer == null)
                {
                    buyer = new ShadowUser { Id = dispute.Escrow.BuyerId };
                    _db.ShadowUsers.Add(buyer);
                }
                dispute.Escrow.Buyer = buyer;
            }

            if (!PayoutAccountRules.IsPresent(dispute.Escrow.Buyer.PayoutAccountNumber))
            {
                await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, dispute.Escrow.Buyer, cancellationToken);
            }

            if (!PayoutAccountRules.IsPresent(dispute.Escrow.Buyer.PayoutAccountNumber))
            {
                throw new BusinessRuleViolationException("Buyer has not linked a bank account to receive the refund.");
            }
        }
        else if (decision is DisputeDecision.Reject or DisputeDecision.ResolveReleaseSeller)
        {
            if (dispute.Escrow.Seller == null)
            {
                var seller = await _db.ShadowUsers.FirstOrDefaultAsync(u => u.Id == dispute.Escrow.SellerId, cancellationToken);
                if (seller == null)
                {
                    seller = new ShadowUser { Id = dispute.Escrow.SellerId };
                    _db.ShadowUsers.Add(seller);
                }
                dispute.Escrow.Seller = seller;
            }

            if (!PayoutAccountRules.IsPresent(dispute.Escrow.Seller.PayoutAccountNumber))
            {
                await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, dispute.Escrow.Seller, cancellationToken);
            }

            if (!PayoutAccountRules.IsPresent(dispute.Escrow.Seller.PayoutAccountNumber))
            {
                throw new BusinessRuleViolationException("Seller does not have a payout bank account.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var nextEscrowStatus = decision == DisputeDecision.Approve
            ? EscrowStatus.RefundQueued
            : EscrowStatus.Releasing;

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await _db.EscrowTransactions
            .Where(row => row.Id == dispute.EscrowId && row.Status == EscrowStatus.Disputed)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, nextEscrowStatus)
                    .SetProperty(row => row.InSettlementBuffer, false)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);
        if (updated != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new BusinessRuleViolationException("Funds are no longer held for dispute resolution.");
        }

        var resolver = await _db.ShadowUsers.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (resolver == null)
        {
            resolver = new ShadowUser
            {
                Id = userId,
                Email = resolverInfo.Email,
                FullName = resolverInfo.FullName,
                Role = resolverInfo.Role,
                IsActive = !resolverInfo.IsSystem,
                CreatedAt = now,
                UpdatedAt = now
            };
            await _db.ShadowUsers.AddAsync(resolver, cancellationToken);
        }

        dispute.AdminNotes = request.Reason.Trim();
        dispute.ResolvedBy = userId;
        dispute.ResolvedBySystem = resolverInfo.IsSystem;
        dispute.ResolvedAt = now;
        dispute.UpdatedAt = now;
        dispute.Escrow.Status = nextEscrowStatus;
        if (decision == DisputeDecision.Approve)
        {
            dispute.Status = DisputeStatus.Resolved;
            dispute.Resolution = DisputeResolution.RefundBuyer;

            var escrow = dispute.Escrow;
            var issuedCodes = DisputeTicketScope.IssuedCodes(escrow);
            if (issuedCodes.Length == 0 || issuedCodes.Distinct(StringComparer.Ordinal).Count() != issuedCodes.Length)
            {
                throw new BusinessRuleViolationException("Unable to identify the tickets issued for this purchase.");
            }

            var linkedListings = await DisputeTicketScope.LoadListingsAsync(_db, escrow, cancellationToken);
            var predecessors = await DisputeTicketScope.LoadPredecessorsAsync(_db, escrow, issuedCodes, cancellationToken);
            var requestedCode = dispute.DisputedTicketCode;
            var disputedCode = requestedCode == null ? null : DisputeTicketScope.ResolveIssuedCode(
                requestedCode, null, issuedCodes, linkedListings, predecessors);
            if (requestedCode != null && disputedCode == null)
            {
                throw new BusinessRuleViolationException("Unable to identify the ticket to refund.");
            }

            var isPartial = issuedCodes.Length > 1 && disputedCode != null;
            var disputedListing = isPartial && linkedListings.Count == issuedCodes.Length
                ? DisputeTicketScope.FindListing(disputedCode!, issuedCodes, linkedListings, predecessors)
                : null;
            var settlement = DisputeSettlementCalculator.Calculate(escrow, isPartial, disputedListing, linkedListings)
                ?? throw new BusinessRuleViolationException("Unable to calculate the amounts for this ticket.");
            dispute.DisputedTicketCode = disputedCode;
            dispute.RefundAmount = settlement.BuyerRefundAmount;

            if (settlement.SellerPayoutAmount > 0)
            {
                if (!PayoutAccountRules.IsPresent(escrow.Seller.PayoutAccountNumber))
                {
                    await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, escrow.Seller, cancellationToken);
                }
                if (!PayoutAccountRules.IsPresent(escrow.Seller.PayoutAccountNumber))
                {
                    throw new BusinessRuleViolationException("Seller does not have a payout bank account to receive partial payout.");
                }

                await AddPayoutAsync(escrow, now, cancellationToken, settlement.SellerPayoutAmount);
            }

            var tokensToCancel = disputedCode != null
                ? new HashSet<string>(StringComparer.Ordinal) { disputedCode }
                : issuedCodes.ToHashSet(StringComparer.Ordinal);

            var organizerIds = linkedListings
                .Where(listing => listing.Event != null)
                .Select(listing => listing.Event.OrganizerId)
                .Distinct()
                .ToList();
            if (organizerIds.Count != 1)
            {
                throw new BusinessRuleViolationException("Unable to identify one organizer for ticket invalidation.");
            }
            if (_organizerGateway == null)
            {
                throw new BusinessRuleViolationException("Organizer ticket invalidation is unavailable.");
            }

            foreach (var ticketCode in tokensToCancel)
            {
                var invalidation = await _organizerGateway.InvalidateTicket(new InvalidateTicketRequest
                {
                    Operation = new OperationContext
                    {
                        OperationId = DeterministicInvalidationOperationId(dispute.Id, userId, ticketCode),
                        VerificationId = dispute.Id.ToString("D"),
                        RequesterRef = userId.ToString("D")
                    },
                    Ticket = new TicketReference
                    {
                        OrganizerId = organizerIds[0].ToString("D"),
                        TicketCode = ticketCode
                    }
                }, cancellationToken);

                if (invalidation.Outcome is not (InvalidateOutcome.Revoked or InvalidateOutcome.AlreadyRevoked) ||
                    invalidation.Ticket is null ||
                    !string.Equals(invalidation.Ticket.OrganizerId, organizerIds[0].ToString("D"), StringComparison.Ordinal) ||
                    !string.Equals(invalidation.Ticket.TicketCode, ticketCode, StringComparison.Ordinal))
                {
                    throw new BusinessRuleViolationException("Organizer did not confirm ticket invalidation.");
                }
            }

            var downstreamListings = await _db.ResaleListings
                .Include(l => l.Ticket)
                .Where(l => l.SellerId == dispute.Escrow.BuyerId)
                .Where(l => l.ListingStatus == ListingStatus.Verified || l.ListingStatus == ListingStatus.Transacting)
                .ToListAsync(cancellationToken);

            foreach (var downstream in downstreamListings)
            {
                var matchesCode = tokensToCancel.Contains(downstream.OriginalTicketCode)
                    || (downstream.Ticket != null && tokensToCancel.Contains(downstream.Ticket.TicketCode));

                if (matchesCode)
                {
                    downstream.ListingStatus = ListingStatus.Cancelled;
                    downstream.UpdatedAt = now;

                    if (downstream.Ticket != null)
                    {
                        downstream.Ticket.Status = TicketStatus.Cancelled;
                        downstream.Ticket.UpdatedAt = now;
                    }

                    // Nếu đang có ai đó giữ chỗ (Pending escrow), hủy luôn escrow giữ chỗ
                    var downstreamEscrows = await _db.EscrowTransactions
                        .Where(e => e.ListingId == downstream.Id && e.Status == EscrowStatus.Pending)
                        .ToListAsync(cancellationToken);

                    foreach (var de in downstreamEscrows)
                    {
                        de.Status = EscrowStatus.Cancelled;
                        de.UnlockAt = now;
                        de.UpdatedAt = now;
                    }
                }
            }

            // Đồng thời cập nhật trạng thái các Ticket entity tương ứng nếu tồn tại
            if (tokensToCancel.Count > 0)
            {
                var affectedTickets = await _db.Tickets
                    .Where(t => t.CurrentOwnerId == escrow.BuyerId && t.EventId == escrow.Listing.EventId &&
                        tokensToCancel.Contains(t.TicketCode))
                    .ToListAsync(cancellationToken);

                foreach (var t in affectedTickets)
                {
                    t.Status = TicketStatus.Cancelled;
                    t.UpdatedAt = now;
                }
            }
        }
        else
        {
            dispute.Status = decision == DisputeDecision.ResolveReleaseSeller
                ? DisputeStatus.Resolved
                : DisputeStatus.Rejected;
            dispute.Resolution = DisputeResolution.ReleaseSeller;
            dispute.RefundAmount = 0;
            await AddPayoutAsync(dispute.Escrow, now, cancellationToken);
        }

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

        return ApiResponse<ResolveDisputeResponse>.SuccessResponse(new ResolveDisputeResponse
        {
            DisputeStatus = dispute.Status.ToString(),
            EscrowStatus = nextEscrowStatus.ToString()
        });
    }

    private async Task AddPayoutAsync(EscrowTransaction escrow, DateTimeOffset now, CancellationToken cancellationToken, decimal? payoutAmount = null)
    {
        if ((payoutAmount ?? escrow.NetSellerPayout) <= 0)
        {
            // BR-L07 safety net: nothing to pay, so no payout row and no bank call.
            return;
        }

        var existing = await _db.PayoutTransactions
            .FirstOrDefaultAsync(row => row.EscrowId == escrow.Id, cancellationToken);
        // An order whose payout failed before the report: the new payout needs a new key.
        PayoutReleaseLetter.NextAttemptAfterFailure(escrow, existing);
        var letter = PayoutReleaseLetter.Create(escrow, escrow.Seller, payoutAmount);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(PayoutRequestedEvent),
            Payload = JsonSerializer.Serialize(letter),
            CreatedAt = now,
            UpdatedAt = now
        });

        var payout = existing;
        if (payout == null)
        {
            payout = new PayoutTransaction
            {
                Id = Guid.NewGuid(),
                EscrowId = escrow.Id,
                SellerId = escrow.SellerId,
                PayoutCode = await PayoutReleaseLetter.UniqueCodeAsync(_db, escrow.Id, cancellationToken),
                CreatedAt = now
            };
            _db.PayoutTransactions.Add(payout);
        }

        PayoutReleaseLetter.Apply(payout, letter, now);
    }

    private static string DeterministicInvalidationOperationId(Guid disputeId, Guid resolverId, string ticketCode)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"ticketshield-invalidate:{disputeId:D}:{resolverId:D}:{ticketCode}"));
        Span<byte> guidBytes = stackalloc byte[16];
        bytes.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes).ToString("D");
    }
}
