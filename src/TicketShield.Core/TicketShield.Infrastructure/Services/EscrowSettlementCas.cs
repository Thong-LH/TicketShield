using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

public class EscrowSettlementCas : IEscrowSettlementCas
{
    private readonly ITicketShieldDbContext _db;

    public EscrowSettlementCas(ITicketShieldDbContext db)
    {
        _db = db;
    }

    public async Task<bool> TryBeginReleaseAsync(Guid escrowId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var escrow = await _db.EscrowTransactions
            .AsNoTracking()
            .Include(row => row.Seller)
            .SingleOrDefaultAsync(row => row.Id == escrowId, cancellationToken);
        if (escrow?.Seller == null || !PayoutAccountRules.IsPresent(escrow.Seller.PayoutAccountNumber))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var won = await TryTransitionFromLockedAsync(escrowId, EscrowStatus.Releasing, cancellationToken);
        if (!won)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        // Đọc lại sau khi đã giữ được dòng: khiếu nại từng vé có thể vừa tách đơn và đổi số tiền.
        escrow = await _db.EscrowTransactions
            .AsNoTracking()
            .Include(row => row.Seller)
            .SingleAsync(row => row.Id == escrowId, cancellationToken);

        if (escrow.NetSellerPayout <= 0)
        {
            // BR-L07 safety net: never send a payout of 0 (or less). The order is closed with nothing to pay.
            var closedAt = DateTimeOffset.UtcNow;
            await _db.EscrowTransactions
                .Where(row => row.Id == escrowId && row.Status == EscrowStatus.Releasing)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, EscrowStatus.Released)
                    .SetProperty(row => row.UpdatedAt, closedAt), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var payout = await _db.PayoutTransactions.FirstOrDefaultAsync(row => row.EscrowId == escrow.Id, cancellationToken);
        // BR-E06: the last payout failed, so this is a retry. Only the winner of the Locked → Releasing
        // compare-and-set gets here, so the attempt number moves by exactly one.
        if (payout?.Status == PayoutStatus.Failed)
        {
            PayoutReleaseLetter.NextAttemptAfterFailure(escrow, payout);
            var retryCount = escrow.RetryCount;
            await _db.EscrowTransactions
                .Where(row => row.Id == escrowId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RetryCount, retryCount), cancellationToken);
        }

        var payoutRequested = PayoutReleaseLetter.Create(escrow, escrow.Seller);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(PayoutRequestedEvent),
            Payload = JsonSerializer.Serialize(payoutRequested),
            CreatedAt = now,
            UpdatedAt = now
        });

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

        PayoutReleaseLetter.Apply(payout, payoutRequested, now);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryRetryDisputePayoutAsync(Guid escrowId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var escrow = await _db.EscrowTransactions
            .AsNoTracking()
            .Include(row => row.Seller)
            .Include(row => row.Dispute)
            .SingleOrDefaultAsync(row => row.Id == escrowId, cancellationToken);
        var payout = await _db.PayoutTransactions
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.EscrowId == escrowId, cancellationToken);
        if (escrow?.Seller == null || payout == null ||
            escrow.Status is not (EscrowStatus.RefundQueued or EscrowStatus.Refunded) ||
            escrow.Dispute?.Resolution != DisputeResolution.RefundBuyer ||
            !PayoutAccountRules.IsPresent(escrow.Seller.PayoutAccountNumber))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var won = await _db.PayoutTransactions
            .Where(row => row.Id == payout.Id && row.Status == PayoutStatus.Failed)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, PayoutStatus.Processing)
                .SetProperty(row => row.UpdatedAt, now), cancellationToken);
        if (won != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        PayoutReleaseLetter.NextAttemptAfterFailure(escrow, payout);
        var retryCount = escrow.RetryCount;
        await _db.EscrowTransactions
            .Where(row => row.Id == escrowId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RetryCount, retryCount), cancellationToken);

        // The seller's share of the dispute is the amount of the failed payout; only the account may be new.
        var letter = PayoutReleaseLetter.Create(escrow, escrow.Seller, payout.Amount);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(PayoutRequestedEvent),
            Payload = JsonSerializer.Serialize(letter),
            CreatedAt = now,
            UpdatedAt = now
        });
        var tracked = await _db.PayoutTransactions.SingleAsync(row => row.Id == payout.Id, cancellationToken);
        PayoutReleaseLetter.Apply(tracked, letter, now);
        tracked.LastErrorMessage = payout.LastErrorMessage;
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<bool> TryBeginDisputeAsync(Guid escrowId, CancellationToken cancellationToken = default)
        => TryTransitionFromLockedAsync(escrowId, EscrowStatus.Disputed, cancellationToken);

    private async Task<bool> TryTransitionFromLockedAsync(
        Guid escrowId,
        EscrowStatus nextStatus,
        CancellationToken cancellationToken)
    {
        var updatedAt = DateTimeOffset.UtcNow;
        var updated = await _db.EscrowTransactions
            .Where(escrow => escrow.Id == escrowId && escrow.Status == EscrowStatus.Locked)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(escrow => escrow.Status, nextStatus)
                    .SetProperty(escrow => escrow.UpdatedAt, updatedAt),
                cancellationToken);

        return updated == 1;
    }
}
