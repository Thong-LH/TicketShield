using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

public class EscrowPayoutSettler : IEscrowPayoutSettler
{
    private readonly ITicketShieldDbContext _db;
    private readonly IEscrowSettlementCas _cas;

    public EscrowPayoutSettler(ITicketShieldDbContext db, IEscrowSettlementCas cas)
    {
        _db = db;
        _cas = cas;
    }

    public async Task<bool> TrySettleAsync(Guid escrowId, CancellationToken cancellationToken = default)
    {
        var escrow = await _db.EscrowTransactions
            .AsNoTracking()
            .Where(row => row.Id == escrowId)
            .Select(row => new { row.SellerId, row.Seller.PayoutAccountNumber })
            .SingleOrDefaultAsync(cancellationToken);

        if (escrow == null)
        {
            return false;
        }

        var sellerAccount = escrow.PayoutAccountNumber;
        if (!PayoutAccountRules.IsPresent(sellerAccount))
        {
            sellerAccount = await TrySyncSellerBankFromIdentityAsync(escrow.SellerId, cancellationToken);
            if (!PayoutAccountRules.IsPresent(sellerAccount))
            {
                return false;
            }
        }

        return await _cas.TryBeginReleaseAsync(escrowId, cancellationToken);
    }

    // Cùng một cách với lúc đăng bán và lúc xử khiếu nại: Identity nằm chung máy chủ DB với Core.
    private async Task<string?> TrySyncSellerBankFromIdentityAsync(Guid sellerId, CancellationToken cancellationToken)
    {
        var bank = new ShadowUser { Id = sellerId };
        if (!await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, bank, cancellationToken))
        {
            return null;
        }

        await _db.ShadowUsers
            .Where(u => u.Id == sellerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PayoutBankCode, bank.PayoutBankCode)
                .SetProperty(u => u.PayoutAccountNumber, bank.PayoutAccountNumber)
                .SetProperty(u => u.PayoutAccountName, bank.PayoutAccountName)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), cancellationToken);

        return bank.PayoutAccountNumber;
    }

    public async Task<bool> TryResumeReleaseAsync(Guid escrowId, CancellationToken cancellationToken = default)
    {
        // FIX Lỗi 02: Khôi phục và tái kích hoạt giải ngân cho escrow bị treo
        var escrow = await _db.EscrowTransactions
            .Include(e => e.PayoutTransaction)
            .FirstOrDefaultAsync(row => row.Id == escrowId, cancellationToken);

        if (escrow == null)
        {
            return false;
        }

        if (escrow.Status != EscrowStatus.Locked && escrow.Status != EscrowStatus.Releasing)
        {
            return false;
        }

        var sellerAccount = await _db.ShadowUsers
            .Where(u => u.Id == escrow.SellerId)
            .Select(u => u.PayoutAccountNumber)
            .FirstOrDefaultAsync(cancellationToken);

        if (!PayoutAccountRules.IsPresent(sellerAccount))
        {
            sellerAccount = await TrySyncSellerBankFromIdentityAsync(escrow.SellerId, cancellationToken);
            if (!PayoutAccountRules.IsPresent(sellerAccount))
            {
                return false;
            }
        }

        if (escrow.PayoutTransaction != null && escrow.PayoutTransaction.Status == PayoutStatus.Failed)
        {
            escrow.PayoutTransaction.Status = PayoutStatus.Pending;
            escrow.PayoutTransaction.LastErrorMessage = null;
            escrow.PayoutTransaction.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

        return await _cas.TryBeginReleaseAsync(escrowId, cancellationToken);
    }
}
