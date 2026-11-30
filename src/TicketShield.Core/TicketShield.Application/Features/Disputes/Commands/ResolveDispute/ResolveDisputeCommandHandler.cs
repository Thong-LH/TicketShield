using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Disputes.Commands.ResolveDispute;

public class ResolveDisputeCommandHandler : IRequestHandler<ResolveDisputeCommand, ApiResponse<ResolveDisputeResponse>>
{
    private readonly ITicketShieldDbContext _db;
    private readonly ICurrentUserService? _currentUser;
    private readonly IOrganizerGateway _organizerGateway;

    public ResolveDisputeCommandHandler(
        ITicketShieldDbContext db, ICurrentUserService? currentUser, IOrganizerGateway organizerGateway)
    {
        _db = db;
        _currentUser = currentUser;
        _organizerGateway = organizerGateway;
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

        var dispute = await _db.Disputes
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
        else if (decision == DisputeDecision.Reject)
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
                Email = _currentUser.Email ?? "staff@ticketshield.vn",
                FullName = _currentUser.FullName ?? _currentUser.Role ?? "Moderator",
                Role = _currentUser.Role == "Admin" ? UserRole.Admin : UserRole.Moderator,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            await _db.ShadowUsers.AddAsync(resolver, cancellationToken);
        }

        dispute.AdminNotes = request.Reason.Trim();
        dispute.ResolvedBy = userId;
        dispute.ResolvedAt = now;
        dispute.UpdatedAt = now;
        dispute.Escrow.Status = nextEscrowStatus;
        if (decision == DisputeDecision.Approve)
        {
            dispute.Status = DisputeStatus.Resolved;
            dispute.Resolution = DisputeResolution.RefundBuyer;
            dispute.RefundAmount = dispute.Escrow.TotalBuyerPaid;

            // FIX BUG "Vé ma" (US-10.2 / SCRUM-325): Cascade Listing Invalidation
            // Buyer mua vé rồi đăng bán lại. Khi Admin duyệt Refund đơn mua gốc,
            // toàn bộ Listing mà Buyer đã tạo từ vé này phải bị Cancelled ngay lập tức,
            // giải phóng giữ chỗ nếu đang Transacting, và đánh dấu TicketStatus = Cancelled.
            var ticketTokens = ComboOrderSplitter.SplitCodes(dispute.Escrow.NewTicketCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            await ConfirmTicketInvalidationsAsync(dispute, ticketTokens, userId, cancellationToken);

            var downstreamListings = await _db.ResaleListings
                .Include(l => l.Ticket)
                .Where(l => l.SellerId == dispute.Escrow.BuyerId)
                .Where(l => l.ListingStatus == ListingStatus.Verified || l.ListingStatus == ListingStatus.Transacting)
                .ToListAsync(cancellationToken);

            foreach (var downstream in downstreamListings)
            {
                var matchesCode = ticketTokens.Contains(downstream.OriginalTicketCode)
                    || (downstream.Ticket != null && ticketTokens.Contains(downstream.Ticket.TicketCode));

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
            if (ticketTokens.Count > 0)
            {
                var affectedTickets = await _db.Tickets
                    .Where(t => ticketTokens.Contains(t.TicketCode))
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
            dispute.Status = DisputeStatus.Rejected;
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

    private async Task ConfirmTicketInvalidationsAsync(
        Dispute dispute, IReadOnlyCollection<string> ticketCodes, Guid resolverId, CancellationToken ct)
    {
        if (ticketCodes.Count == 0)
            throw new BusinessRuleViolationException("Unable to identify the issued tickets to refund.");

        var organizerId = await _db.ResaleListings
            .Where(listing => listing.Id == dispute.Escrow.ListingId)
            .Select(listing => listing.Event.OrganizerId)
            .SingleOrDefaultAsync(ct);
        if (organizerId == Guid.Empty)
            throw new BusinessRuleViolationException("Unable to identify the organizer for ticket invalidation.");

        foreach (var ticketCode in ticketCodes)
        {
            var reference = new TicketReference { OrganizerId = organizerId.ToString("D"), TicketCode = ticketCode };
            var result = await _organizerGateway.InvalidateTicket(new InvalidateTicketRequest
            {
                Operation = new OperationContext
                {
                    OperationId = InvalidationOperationId(dispute.Id, resolverId, ticketCode),
                    VerificationId = dispute.Id.ToString("D"),
                    RequesterRef = resolverId.ToString("D")
                },
                Ticket = reference
            }, ct);

            if (result.Outcome is not (InvalidateOutcome.Revoked or InvalidateOutcome.AlreadyRevoked) ||
                !reference.Equals(result.Ticket))
                throw new BusinessRuleViolationException("Organizer did not confirm ticket invalidation.");
        }
    }

    private static string InvalidationOperationId(Guid disputeId, Guid resolverId, string ticketCode)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"ticketshield-invalidate:{disputeId:D}:{resolverId:D}:{ticketCode}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    private async Task AddPayoutAsync(EscrowTransaction escrow, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var letter = PayoutReleaseLetter.Create(escrow, escrow.Seller);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(PayoutRequestedEvent),
            Payload = JsonSerializer.Serialize(letter),
            CreatedAt = now,
            UpdatedAt = now
        });

        var payout = await _db.PayoutTransactions
            .FirstOrDefaultAsync(row => row.EscrowId == escrow.Id, cancellationToken);
        if (payout == null)
        {
            payout = new PayoutTransaction
            {
                Id = Guid.NewGuid(),
                EscrowId = escrow.Id,
                SellerId = escrow.SellerId,
                PayoutCode = PayoutReleaseLetter.Code(escrow.Id),
                CreatedAt = now
            };
            _db.PayoutTransactions.Add(payout);
        }

        PayoutReleaseLetter.Apply(payout, letter, now);
    }
}
