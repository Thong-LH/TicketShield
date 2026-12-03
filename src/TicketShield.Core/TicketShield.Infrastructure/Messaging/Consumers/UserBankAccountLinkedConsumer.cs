using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Events;
using TicketShield.Domain.Entities;

namespace TicketShield.Infrastructure.Messaging.Consumers;

public class UserBankAccountLinkedConsumer : IConsumer<IUserBankAccountLinkedEvent>
{
    private readonly ITicketShieldDbContext _context;
    private readonly ILogger<UserBankAccountLinkedConsumer> _logger;
    private readonly IPayoutRetryService? _payoutRetries;

    public UserBankAccountLinkedConsumer(
        ITicketShieldDbContext context,
        ILogger<UserBankAccountLinkedConsumer> logger,
        IPayoutRetryService? payoutRetries = null)
    {
        _context = context;
        _logger = logger;
        _payoutRetries = payoutRetries;
    }

    public async Task Consume(ConsumeContext<IUserBankAccountLinkedEvent> context)
    {
        var message = context.Message;
        var seller = await _context.ShadowUsers
            .FirstOrDefaultAsync(user => user.Id == message.UserId, context.CancellationToken);

        if (seller == null)
        {
            seller = new ShadowUser
            {
                Id = message.UserId,
                CreatedAt = DateTimeOffset.UtcNow
            };
            await _context.ShadowUsers.AddAsync(seller, context.CancellationToken);
        }

        seller.PayoutBankCode = message.BankCode;
        seller.PayoutAccountNumber = message.AccountNumber;
        seller.PayoutAccountName = message.AccountHolderName;
        seller.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(context.CancellationToken);
        _logger.LogInformation(
            "[EventBus] Recorded payout bank account for ShadowUser UserId: {UserId}",
            message.UserId);

        // BR-E06: a new account is the seller's answer to a failed payout. Ask for it again now instead
        // of waiting for the hourly retry.
        if (_payoutRetries != null)
        {
            try
            {
                var sent = await _payoutRetries.RetryFailedPayoutsAsync(message.UserId, dueOnly: false, context.CancellationToken);
                if (sent > 0)
                {
                    _logger.LogInformation("Retried {Count} failed payout(s) after seller {UserId} changed the bank account", sent, message.UserId);
                }
            }
            catch (Exception ex)
            {
                // The account is saved; the hourly retry still picks the payouts up.
                _logger.LogWarning(ex, "Immediate payout retry failed for seller {UserId}", message.UserId);
            }
        }
    }
}
