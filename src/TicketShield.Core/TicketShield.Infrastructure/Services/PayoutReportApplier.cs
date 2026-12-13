using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

public class PayoutReportApplier : IPayoutReportApplier
{
    /// <summary>Shown when Settlement did not say why (reports from before the reason was sent).</summary>
    public const string UnknownFailureReason = "The bank did not accept the payout (no reason given).";

    private readonly ITicketShieldDbContext _db;
    private readonly IPayoutRealtimeNotifier? _payoutNotifier;
    private readonly IEmailService? _emailService;
    private readonly IEmailTemplateService? _emailTemplates;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PayoutReportApplier> _logger;

    public PayoutReportApplier(
        ITicketShieldDbContext db,
        IPayoutRealtimeNotifier? payoutNotifier = null,
        IEmailService? emailService = null,
        IEmailTemplateService? emailTemplates = null,
        IConfiguration? configuration = null,
        ILogger<PayoutReportApplier>? logger = null)
    {
        _db = db;
        _payoutNotifier = payoutNotifier;
        _emailService = emailService;
        _emailTemplates = emailTemplates;
        _configuration = configuration ?? new ConfigurationBuilder().Build();
        _logger = logger ?? new LoggerFactory().CreateLogger<PayoutReportApplier>();
    }

    public Task<bool> ApplyAsync(Guid escrowId, bool succeeded, string? bankReference, CancellationToken cancellationToken = default)
        => ApplyAsync(new PayoutReport(escrowId, succeeded, bankReference), cancellationToken);

    public async Task<bool> ApplyAsync(PayoutReport report, CancellationToken cancellationToken = default)
    {
        var escrowId = report.EscrowId;
        var succeeded = report.Succeeded;
        var bankReference = report.BankReference;
        var escrow = await _db.EscrowTransactions
            .Include(row => row.Seller)
            .Include(row => row.Dispute)
            .Include(row => row.Listing)
                .ThenInclude(l => l.Event)
            .Include(row => row.Listing)
                .ThenInclude(l => l.Tier)
            .SingleOrDefaultAsync(row => row.Id == escrowId, cancellationToken);

        if (escrow == null || (escrow.Status != EscrowStatus.Releasing &&
            !(escrow.Status is EscrowStatus.RefundQueued or EscrowStatus.Refunded &&
              escrow.Dispute?.Resolution == DisputeResolution.RefundBuyer)))
        {
            return false;
        }

        var payout = await _db.PayoutTransactions.FirstOrDefaultAsync(row => row.EscrowId == escrowId, cancellationToken);
        if (payout == null)
        {
            return false;
        }

        // A late answer about an older attempt must not touch the attempt in flight (BR-E06 retries use a
        // new key each time). Without a key (old callers) the report is about the current attempt.
        if (!string.IsNullOrWhiteSpace(report.IdempotencyKey) &&
            !string.Equals(report.IdempotencyKey, PayoutIdempotency.Key(escrowId, payout.RetryCount), StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Ignored payout report for an older attempt. EscrowId={EscrowId} Key={Key} CurrentAttempt={Attempt}",
                escrowId, report.IdempotencyKey, payout.RetryCount);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (succeeded)
        {
            if (!string.IsNullOrWhiteSpace(payout.BankReferenceCode))
            {
                return false;
            }

            payout.Status = PayoutStatus.Success;
            payout.BankReferenceCode = bankReference;
            payout.ProcessedAt = now;
            payout.UpdatedAt = now;
            if (escrow.Status == EscrowStatus.Releasing)
            {
                escrow.Status = EscrowStatus.Released;
                escrow.InSettlementBuffer = false;
                escrow.UpdatedAt = now;
            }
            await _db.SaveChangesAsync(cancellationToken);

            if (_payoutNotifier != null)
            {
                var payload = new
                {
                    EscrowId = escrow.Id,
                    ListingId = escrow.ListingId,
                    SellerId = escrow.SellerId,
                    Amount = payout.Amount,
                    NetSellerPayout = payout.Amount,
                    BankCode = payout.RecipientBankCode,
                    AccountNumber = payout.RecipientAccountNumber,
                    AccountName = payout.RecipientAccountName,
                    BankReference = bankReference,
                    Status = "Success",
                    ProcessedAt = now
                };
                await _payoutNotifier.NotifyPayoutCompletedAsync(escrow.SellerId, escrow.Id, escrow.ListingId, payload, cancellationToken);
            }

            if (_emailService != null && _emailTemplates != null)
            {
                await TrySendPayoutStatementEmailAsync(escrow, payout, bankReference, now, cancellationToken);
            }

            return true;
        }

        if (payout.Status == PayoutStatus.Failed)
        {
            return false;
        }

        var firstFailure = payout.RetryCount == 0;
        payout.Status = PayoutStatus.Failed;
        payout.LastErrorMessage = string.IsNullOrWhiteSpace(report.FailureReason)
            ? UnknownFailureReason
            : report.FailureReason.Trim();
        // UpdatedAt of a failed payout is when it failed: PayoutRetryWorker asks again one interval later.
        payout.UpdatedAt = now;

        // FIX Lỗi 02: Khôi phục escrow.Status về Locked và tắt InSettlementBuffer
        // để không bị đóng băng vĩnh viễn ở trạng thái Releasing.
        // Khi seller liên kết STK hợp lệ mới, tiền sẽ được kích hoạt giải ngân lại.
        if (escrow.Status == EscrowStatus.Releasing)
        {
            escrow.Status = EscrowStatus.Locked;
            escrow.InSettlementBuffer = false;
            escrow.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogWarning(
            "Payout failed and will be retried. EscrowId={EscrowId} PayoutCode={PayoutCode} Attempt={Attempt} Reason={Reason}",
            escrow.Id, payout.PayoutCode, payout.RetryCount, payout.LastErrorMessage);

        // BR-E06: the seller and the admins hear about it once, on the first failure. Later failures only
        // update the reason shown on the seller and admin pages.
        if (firstFailure && _emailService != null)
        {
            await TrySendPayoutFailedEmailsAsync(escrow, payout, cancellationToken);
        }

        return true;
    }

    private async Task TrySendPayoutFailedEmailsAsync(
        EscrowTransaction escrow,
        PayoutTransaction payout,
        CancellationToken cancellationToken)
    {
        var retryMinutes = PayoutRetrySettings.RetryInterval(_configuration).TotalMinutes;
        var orderCode = escrow.PaymentReference ?? payout.PayoutCode;
        var reason = System.Net.WebUtility.HtmlEncode(payout.LastErrorMessage ?? UnknownFailureReason);
        var ticketCodes = System.Net.WebUtility.HtmlEncode(await SellerTicketCodesAsync(escrow, cancellationToken));
        try
        {
            var sellerEmail = escrow.Seller?.Email;
            if (!string.IsNullOrWhiteSpace(sellerEmail))
            {
                var sellerName = System.Net.WebUtility.HtmlEncode(escrow.Seller?.FullName ?? "there");
                var failedSubject = $"TicketShield — Payout {payout.PayoutCode} failed, we will try again";
                var failedHtml = $"<p>Hello {sellerName},</p>" +
                    $"<p>We could not pay out <strong>{payout.Amount:N0} VNĐ</strong> for order {orderCode} " +
                    $"(tickets: {ticketCodes}) to your bank account.</p>" +
                    "<p>Payout status: <strong>Failed, will be retried</strong>.</p>" +
                    $"<p>Reason: {reason}</p>" +
                    $"<p>Your money is safe and stays held by TicketShield. We try again automatically every {retryMinutes:0} minutes. " +
                    "If your bank account number is wrong, update it in your profile: we try again right away.</p>";
                if (_emailService is ITrackedEmailService trackedFailedEmail)
                {
                    await trackedFailedEmail.SendTrackedEmailAsync(
                        sellerEmail,
                        failedSubject,
                        failedHtml,
                        "SellerPayoutFailed",
                        escrow.Id,
                        cancellationToken);
                }
                else
                {
                    await _emailService!.SendEmailAsync(
                        sellerEmail,
                        failedSubject,
                        failedHtml,
                        cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send the payout-failed email to the seller for EscrowId {EscrowId}", escrow.Id);
        }

        try
        {
            var adminEmails = await _db.ShadowUsers
                .AsNoTracking()
                .Where(user => user.Role == UserRole.Admin && user.IsActive && user.Email != "")
                .Select(user => user.Email)
                .ToListAsync(cancellationToken);
            var configured = _configuration["Alerts:AdminEmail"];
            if (!string.IsNullOrWhiteSpace(configured))
            {
                adminEmails.Add(configured.Trim());
            }

            foreach (var adminEmail in adminEmails.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await _emailService!.SendEmailAsync(
                    adminEmail,
                    $"[TicketShield admin] Payout {payout.PayoutCode} failed",
                    $"<p>The payout of <strong>{payout.Amount:N0} VNĐ</strong> for order {orderCode} failed.</p>" +
                    $"<p>Reason: {reason}</p>" +
                    $"<p>The money stays held. TicketShield retries every {retryMinutes:0} minutes and at once when the seller changes the bank account. " +
                    "The order shows as \"Payout retrying\" in Admin Transactions.</p>",
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send the payout-failed alert to the admins for EscrowId {EscrowId}", escrow.Id);
        }
    }

    private async Task TrySendPayoutStatementEmailAsync(
        EscrowTransaction escrow,
        PayoutTransaction payout,
        string? bankReference,
        DateTimeOffset processedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            var sellerEmail = escrow.Seller?.Email;
            var sellerName = escrow.Seller?.FullName;

            if (string.IsNullOrWhiteSpace(sellerEmail))
            {
                var synced = await TrySyncSellerEmailFromIdentityAsync(escrow.SellerId, cancellationToken);
                if (synced != null)
                {
                    sellerEmail = synced.Value.Email;
                    sellerName = string.IsNullOrWhiteSpace(sellerName) ? synced.Value.FullName : sellerName;
                }
            }

            if (string.IsNullOrWhiteSpace(sellerEmail))
            {
                _logger.LogWarning("Cannot send payout statement email: seller email not found for SellerId {SellerId}", escrow.SellerId);
                return;
            }

            var sellerFee = escrow.SellerFee;
            if (escrow.NetSellerPayout > 0 && payout.Amount < escrow.NetSellerPayout)
            {
                sellerFee = Math.Round(sellerFee * payout.Amount / escrow.NetSellerPayout, 0, MidpointRounding.AwayFromZero);
            }
            var grossPrice = payout.Amount + sellerFee;
            var eventName = escrow.Listing?.Event?.Name ?? "TicketShield Event Ticket";
            var tierName = escrow.Listing?.Tier?.TierName ?? "Standard Pass";
            // Seller's own code only: the buyer's new code (NewTicketCode) must never reach the seller.
            var ticketCode = await SellerTicketCodesAsync(escrow, cancellationToken);
            var displayName = !string.IsNullOrWhiteSpace(sellerName)
                ? sellerName
                : (payout.RecipientAccountName ?? "Valued Customer");

            var html = _emailTemplates!.GetSellerPayoutStatementEmailHtml(
                sellerName: displayName,
                payoutCode: payout.PayoutCode,
                bankReference: bankReference ?? payout.BankReferenceCode ?? "N/A",
                escrowCode: escrow.PaymentReference ?? $"ESC-{escrow.Id.ToString("N")[..8].ToUpperInvariant()}",
                eventName: eventName,
                tierName: tierName,
                ticketCode: ticketCode,
                grossPrice: grossPrice,
                sellerFee: sellerFee,
                netPayout: payout.Amount,
                bankCode: payout.RecipientBankCode ?? "NAPAS 247",
                accountNumber: payout.RecipientAccountNumber ?? "N/A",
                accountName: payout.RecipientAccountName ?? displayName,
                processedAt: processedAt.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss")
            );

            var statementSubject = $"[TicketShield] Payout Statement #{payout.PayoutCode} - Successful";
            if (_emailService is ITrackedEmailService trackedStatementEmail)
            {
                await trackedStatementEmail.SendTrackedEmailAsync(
                    sellerEmail,
                    statementSubject,
                    html,
                    "SellerPayoutStatement",
                    escrow.Id,
                    cancellationToken);
            }
            else
            {
                await _emailService!.SendEmailAsync(
                    sellerEmail,
                    statementSubject,
                    html,
                    cancellationToken);
            }

            _logger.LogInformation("Payout statement email successfully sent to {Email} for PayoutCode {PayoutCode}", sellerEmail, payout.PayoutCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send payout statement email for EscrowId {EscrowId}", escrow.Id);
        }
    }

    private async Task<string> SellerTicketCodesAsync(EscrowTransaction escrow, CancellationToken cancellationToken)
    {
        var codes = await _db.EscrowTransactionListings
            .AsNoTracking()
            .Where(link => link.EscrowId == escrow.Id)
            .Select(link => link.Listing.OriginalTicketCode)
            .ToListAsync(cancellationToken);
        codes = codes.Where(code => !string.IsNullOrWhiteSpace(code)).Distinct().OrderBy(code => code).ToList();
        if (codes.Count > 0)
        {
            return string.Join(", ", codes);
        }

        return string.IsNullOrWhiteSpace(escrow.Listing?.OriginalTicketCode) ? "N/A" : escrow.Listing.OriginalTicketCode;
    }

    private async Task<(string Email, string FullName)?> TrySyncSellerEmailFromIdentityAsync(Guid sellerId, CancellationToken cancellationToken)
    {
        try
        {
            var identityConnStr = _configuration.GetConnectionString("IdentityConnection")
                ?? "Host=localhost;Port=5432;Database=identity_db;Username=postgres;Password=12345";
            await using var conn = new Npgsql.NpgsqlConnection(identityConnStr);
            await conn.OpenAsync(cancellationToken);
            await using var cmd = new Npgsql.NpgsqlCommand(
                "SELECT \"Email\", \"FullName\" FROM users WHERE \"Id\" = @userId LIMIT 1;", conn);
            cmd.Parameters.AddWithValue("userId", sellerId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var email = reader.GetString(0);
                var fullName = reader.GetString(1);

                await _db.ShadowUsers
                    .Where(u => u.Id == sellerId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.Email, email)
                        .SetProperty(u => u.FullName, fullName)
                        .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), cancellationToken);

                return (email, fullName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync seller email from identity_db for SellerId {SellerId}", sellerId);
        }

        return null;
    }
}
