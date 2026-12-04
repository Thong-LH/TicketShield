using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

/// <inheritdoc />
public class PayoutRetryService : IPayoutRetryService
{
    public const string WaitingForValidAccountReason =
        "The seller's bank account number is not valid (it must be 6 to 19 digits). Waiting for the seller to update it.";

    private readonly ITicketShieldDbContext _db;
    private readonly IEscrowSettlementCas _cas;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PayoutRetryService> _logger;

    public PayoutRetryService(
        ITicketShieldDbContext db,
        IEscrowSettlementCas cas,
        IConfiguration? configuration = null,
        ILogger<PayoutRetryService>? logger = null)
    {
        _db = db;
        _cas = cas;
        _configuration = configuration ?? new ConfigurationBuilder().Build();
        _logger = logger ?? NullLogger<PayoutRetryService>.Instance;
    }

    public async Task<int> RetryFailedPayoutsAsync(Guid? sellerId, bool dueOnly, CancellationToken cancellationToken = default)
    {
        var dueBefore = DateTimeOffset.UtcNow - PayoutRetrySettings.RetryInterval(_configuration);
        var query = _db.PayoutTransactions
            .AsNoTracking()
            .Where(payout => payout.Status == PayoutStatus.Failed)
            .Where(payout => payout.Escrow.Status == EscrowStatus.Locked ||
                ((payout.Escrow.Status == EscrowStatus.RefundQueued || payout.Escrow.Status == EscrowStatus.Refunded) &&
                 payout.Escrow.Dispute != null && payout.Escrow.Dispute.Resolution == DisputeResolution.RefundBuyer));
        if (sellerId.HasValue)
        {
            query = query.Where(payout => payout.Escrow.SellerId == sellerId.Value);
        }

        if (dueOnly)
        {
            query = query.Where(payout => payout.UpdatedAt <= dueBefore);
        }

        var escrowIds = await query
            .OrderBy(payout => payout.UpdatedAt)
            .Select(payout => payout.EscrowId)
            .ToListAsync(cancellationToken);

        var sent = 0;
        foreach (var escrowId in escrowIds)
        {
            try
            {
                // The hourly pass reads the account from Identity again (the account event may have been
                // lost). The account-change pass trusts the event it just applied: Identity publishes the
                // event before it commits, so reading Identity there could bring back the old account.
                if (await RetryOneAsync(escrowId, refreshFromIdentity: dueOnly, cancellationToken))
                {
                    sent++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One bad order must not stop the others; it is picked up again next cycle.
                _logger.LogError(ex, "Payout retry failed for EscrowId {EscrowId}", escrowId);
            }
        }

        return sent;
    }

    public Task<bool> RetryAsync(Guid escrowId, CancellationToken cancellationToken = default)
        => RetryOneAsync(escrowId, refreshFromIdentity: false, cancellationToken);

    private async Task<bool> RetryOneAsync(Guid escrowId, bool refreshFromIdentity, CancellationToken cancellationToken)
    {
        var order = await _db.EscrowTransactions
            .AsNoTracking()
            .Where(escrow => escrow.Id == escrowId)
            .Select(escrow => new
            {
                escrow.Status,
                escrow.SellerId,
                PayoutStatus = escrow.PayoutTransaction != null ? escrow.PayoutTransaction.Status : (PayoutStatus?)null
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (order?.PayoutStatus != PayoutStatus.Failed)
        {
            return false;
        }

        // The seller may have changed the account in Identity while the account event was lost: read it again.
        var seller = await _db.ShadowUsers.SingleOrDefaultAsync(user => user.Id == order.SellerId, cancellationToken);
        if (refreshFromIdentity && seller != null &&
            await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, seller, cancellationToken))
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        var account = seller?.PayoutAccountNumber?.Trim() ?? string.Empty;
        if (!PayoutAccountRules.IsValidAccountNumber(account))
        {
            // Sending it would only fail again. Say why, and look again one interval later.
            var now = DateTimeOffset.UtcNow;
            await _db.PayoutTransactions
                .Where(payout => payout.EscrowId == escrowId && payout.Status == PayoutStatus.Failed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(payout => payout.LastErrorMessage, WaitingForValidAccountReason)
                    .SetProperty(payout => payout.UpdatedAt, now), cancellationToken);
            return false;
        }

        var started = order.Status == EscrowStatus.Locked
            ? await _cas.TryBeginReleaseAsync(escrowId, cancellationToken)
            : await _cas.TryRetryDisputePayoutAsync(escrowId, cancellationToken);
        if (started)
        {
            _logger.LogInformation("Payout retry sent for EscrowId {EscrowId}", escrowId);
        }

        return started;
    }
}
