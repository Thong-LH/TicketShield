using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

public class AutomaticSettlementWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AutomaticSettlementWorker> _logger;
    private readonly TimeSpan _checkInterval;
    private DateTimeOffset _nextMissingAccountCheck = DateTimeOffset.MinValue;

    /// <summary>D16: a seller without a payout account is reminded at most once a day.</summary>
    public static readonly TimeSpan MissingAccountReminderEvery = TimeSpan.FromHours(24);

    public AutomaticSettlementWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<AutomaticSettlementWorker> logger,
        TimeSpan? checkInterval = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _checkInterval = checkInterval ?? TimeSpan.FromSeconds(3);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AutomaticSettlementWorker started with check interval {Interval} seconds.", _checkInterval.TotalSeconds);
        try
        {
            using var timer = new PeriodicTimer(_checkInterval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ProcessAutomaticPayoutsAsync(stoppingToken);
                    if (DateTimeOffset.UtcNow >= _nextMissingAccountCheck)
                    {
                        _nextMissingAccountCheck = DateTimeOffset.UtcNow.AddMinutes(10);
                        await RemindMissingPayoutAccountsAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "An error occurred while executing automatic seller payout settlements.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> ProcessAutomaticPayoutsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();

        // FIX Lỗi 03: Non-blocking Distributed Advisory Lock (Leader Election)
        var lockKey = ComputeWorkerLockKey(nameof(AutomaticSettlementWorker));
        await using var workerLock = await dbContext.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock == null)
        {
            _logger.LogDebug("Another instance is already processing automatic settlements. Skipping cycle.");
            return 0;
        }

        var settler = scope.ServiceProvider.GetRequiredService<IEscrowPayoutSettler>();
        var now = DateTimeOffset.UtcNow;
        var dueEscrowIds = await dbContext.EscrowTransactions
            .Include(escrow => escrow.Seller)
            .Where(escrow => escrow.Status == EscrowStatus.Locked &&
                             escrow.InSettlementBuffer &&
                             escrow.UnlockAt.HasValue &&
                             escrow.UnlockAt.Value <= now &&
                             // FIX Lỗi 01: Bỏ qua escrow của seller chưa liên kết STK.
                             // Tránh vòng lặp quét DB vô tận 60s/lần khi TrySettleAsync luôn return false.
                             // Escrow sẽ tự được quét lại ngay sau khi Seller liên kết STK qua LinkBankAccountCommand.
                             !string.IsNullOrEmpty(escrow.Seller.PayoutAccountNumber))
            .Select(escrow => escrow.Id)
            .ToListAsync(ct);

        var settled = 0;
        foreach (var escrowId in dueEscrowIds)
        {
            if (await settler.TrySettleAsync(escrowId, ct))
            {
                settled++;
            }
        }

        return settled;
    }

    /// <summary>
    /// D16 / BR-G07: orders that are due but whose seller has no payout account. First ask Identity again (the
    /// seller may have linked one; then the normal payout starts at once). Otherwise email the seller, at most
    /// once a day, and tell the admins in one email. Returns how many sellers were reminded.
    /// </summary>
    public async Task<int> RemindMissingPayoutAccountsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        await using var workerLock = await dbContext.TryAcquireWorkerLockAsync(ComputeWorkerLockKey(nameof(RemindMissingPayoutAccountsAsync)), ct);
        if (workerLock == null)
        {
            return 0;
        }

        var settler = scope.ServiceProvider.GetRequiredService<IEscrowPayoutSettler>();
        var email = scope.ServiceProvider.GetService<IEmailService>();
        var alerts = scope.ServiceProvider.GetService<IAdminAlertService>();
        var now = DateTimeOffset.UtcNow;
        var waiting = await dbContext.EscrowTransactions
            .AsNoTracking()
            .Where(escrow => escrow.Status == EscrowStatus.Locked &&
                             escrow.InSettlementBuffer &&
                             escrow.UnlockAt.HasValue &&
                             escrow.UnlockAt.Value <= now &&
                             (escrow.Seller.PayoutAccountNumber == null || escrow.Seller.PayoutAccountNumber.Trim() == ""))
            .Select(escrow => new { escrow.Id, escrow.SellerId, escrow.NetSellerPayout, escrow.PaymentReference })
            .ToListAsync(ct);

        var reminded = new List<(string Name, string Email, int Orders, decimal Amount)>();
        foreach (var seller in waiting.GroupBy(row => row.SellerId))
        {
            // Linked in the meantime? TrySettleAsync syncs the account from Identity and starts the payout.
            var paid = 0;
            foreach (var order in seller)
            {
                if (await settler.TrySettleAsync(order.Id, ct))
                {
                    paid++;
                }
            }
            if (paid > 0)
            {
                continue;
            }

            var user = await dbContext.ShadowUsers.FirstOrDefaultAsync(u => u.Id == seller.Key, ct);
            if (user == null || PayoutAccountRules.IsPresent(user.PayoutAccountNumber) ||
                (user.PayoutAccountReminderSentAt.HasValue && user.PayoutAccountReminderSentAt.Value > now - MissingAccountReminderEvery))
            {
                continue;
            }

            var total = seller.Sum(order => order.NetSellerPayout);
            if (email != null && !string.IsNullOrWhiteSpace(user.Email))
            {
                try
                {
                    await email.SendEmailAsync(user.Email, "[TicketShield] Add a bank account to receive your money",
                        $"<p>Hello {System.Net.WebUtility.HtmlEncode(user.FullName)},</p>" +
                        $"<p>{total:N0} VNĐ from {seller.Count()} sold order(s) ({System.Net.WebUtility.HtmlEncode(string.Join(", ", seller.Select(o => o.PaymentReference)))}) " +
                        "is ready to be paid to you, but your account has no bank account for payouts.</p>" +
                        "<p>Add one in your profile. The payment starts automatically right after. We will remind you every day until then.</p>",
                        ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Missing payout account reminder failed for seller {SellerId}.", user.Id);
                }
            }

            user.PayoutAccountReminderSentAt = now;
            user.UpdatedAt = now;
            await dbContext.SaveChangesAsync(ct);
            reminded.Add((user.FullName, user.Email, seller.Count(), total));
        }

        if (reminded.Count > 0 && alerts != null)
        {
            await alerts.NotifyAdminsAsync(
                $"[TicketShield] {reminded.Count} seller(s) cannot be paid: no bank account",
                "<p>These sellers have money due but no payout account. They were emailed today and will be reminded daily:</p><ul>" +
                string.Concat(reminded.Select(r =>
                    $"<li>{System.Net.WebUtility.HtmlEncode(r.Name)} ({System.Net.WebUtility.HtmlEncode(r.Email)}): {r.Orders} order(s), {r.Amount:N0} VNĐ</li>")) +
                "</ul>",
                ct);
        }

        return reminded.Count;
    }

    private static long ComputeWorkerLockKey(string workerName)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("ts:worker:" + workerName));
        return BitConverter.ToInt64(hash, 0);
    }
}
