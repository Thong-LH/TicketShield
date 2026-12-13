using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

public sealed class SimulatedRefundWorker(IServiceScopeFactory scopes, ILogger<SimulatedRefundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var count = await ProcessQueuedAsync(stoppingToken);
                    if (count > 0) logger.LogInformation("Simulated refunds for {Count} queued transactions.", count);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not process simulated refunds.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> ProcessQueuedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var email = scope.ServiceProvider.GetService<IEmailService>();

        var queued = await db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Status == EscrowStatus.RefundQueued)
            .Select(e => new
            {
                e.Id,
                e.PaymentReference,
                e.TotalBuyerPaid,
                ApprovedRefund = e.Dispute != null && e.Dispute.Resolution == DisputeResolution.RefundBuyer
                    ? (decimal?)e.Dispute.RefundAmount
                    : null,
                e.RecipientEmail,
                BuyerEmail = e.Buyer.Email,
                BuyerName = e.Buyer.FullName
            })
            .ToListAsync(ct);

        var refunded = 0;
        foreach (var escrow in queued)
        {
            // Conditional update: a row another instance already refunded is skipped, so the buyer is emailed once.
            var now = DateTimeOffset.UtcNow;
            var changed = await db.EscrowTransactions
                .Where(e => e.Id == escrow.Id && e.Status == EscrowStatus.RefundQueued)
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, EscrowStatus.Refunded)
                    .SetProperty(e => e.RefundedAt, (DateTimeOffset?)now)
                    .SetProperty(e => e.UpdatedAt, now), ct);
            if (changed == 0) continue;
            refunded++;

            var to = escrow.ApprovedRefund.HasValue || string.IsNullOrWhiteSpace(escrow.RecipientEmail)
                ? escrow.BuyerEmail
                : escrow.RecipientEmail;
            if (email is null || string.IsNullOrWhiteSpace(to)) continue;
            try
            {
                var refundHtml = $"<p>Hello {System.Net.WebUtility.HtmlEncode(escrow.BuyerName)},</p>" +
                    $"<p>A refund of {(escrow.ApprovedRefund ?? escrow.TotalBuyerPaid):N0} VNĐ was simulated for transaction {System.Net.WebUtility.HtmlEncode(escrow.PaymentReference)}. No money was transferred.</p>";
                if (email is ITrackedEmailService trackedRefundEmail)
                {
                    await trackedRefundEmail.SendTrackedEmailAsync(
                        to,
                        "TicketShield — Test refund completed",
                        refundHtml,
                        "BuyerRefundCompleted",
                        escrow.Id,
                        ct);
                }
                else
                {
                    await email.SendEmailAsync(
                        to,
                        "TicketShield — Test refund completed",
                        refundHtml,
                        ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not send the refund email for EscrowId {EscrowId}.", escrow.Id);
            }
        }

        return refunded + await ProcessLedgerReturnsAsync(db, email, ct);
    }

    /// <summary>
    /// BR-E07: money the ledger sends back (a duplicate or extra transfer, too little, a late extra, or an
    /// unmatched transfer after 72 hours) is returned to the sending account the same simulated way.
    /// </summary>
    public async Task<int> ProcessLedgerReturnsAsync(ITicketShieldDbContext db, IEmailService? email, CancellationToken ct)
    {
        var queued = await db.IncomingTransfers.AsNoTracking()
            .Where(t => t.RefundStatus == IncomingRefundStatus.Queued)
            .Select(t => new
            {
                t.Id,
                t.EscrowId,
                t.BankReference,
                t.RefundAmount,
                t.PaymentReference,
                BuyerEmail = t.Escrow != null ? (t.Escrow.RecipientEmail ?? t.Escrow.Buyer.Email) : null,
                BuyerName = t.Escrow != null ? t.Escrow.Buyer.FullName : null
            })
            .ToListAsync(ct);

        var returned = 0;
        foreach (var transfer in queued)
        {
            var now = DateTimeOffset.UtcNow;
            var changed = await db.IncomingTransfers
                .Where(t => t.Id == transfer.Id && t.RefundStatus == IncomingRefundStatus.Queued)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.RefundStatus, IncomingRefundStatus.Refunded)
                    .SetProperty(t => t.RefundedAt, (DateTimeOffset?)now)
                    .SetProperty(t => t.UpdatedAt, now), ct);
            if (changed == 0) continue;
            returned++;
            logger.LogInformation("Simulated return of {Amount} VND for bank transfer {BankReference}.", transfer.RefundAmount, transfer.BankReference);

            if (email is null || string.IsNullOrWhiteSpace(transfer.BuyerEmail)) continue;
            try
            {
                var transferRefundHtml = $"<p>Hello {System.Net.WebUtility.HtmlEncode(transfer.BuyerName)},</p>" +
                    $"<p>{transfer.RefundAmount:N0} VNĐ from your transfer {System.Net.WebUtility.HtmlEncode(transfer.BankReference)}" +
                    $"{(string.IsNullOrWhiteSpace(transfer.PaymentReference) ? "" : " for " + System.Net.WebUtility.HtmlEncode(transfer.PaymentReference))}" +
                    " was returned to the account it came from (simulated). No money was transferred.</p>";
                if (email is ITrackedEmailService trackedTransferRefund)
                {
                    await trackedTransferRefund.SendTrackedEmailAsync(
                        transfer.BuyerEmail,
                        "TicketShield — Test refund completed",
                        transferRefundHtml,
                        "BuyerTransferRefund",
                        transfer.EscrowId ?? transfer.Id,
                        ct);
                }
                else
                {
                    await email.SendEmailAsync(
                        transfer.BuyerEmail,
                        "TicketShield — Test refund completed",
                        transferRefundHtml,
                        ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not send the return email for transfer {BankReference}.", transfer.BankReference);
            }
        }

        return returned;
    }
}
