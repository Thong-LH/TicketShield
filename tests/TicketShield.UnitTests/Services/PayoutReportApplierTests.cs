using Microsoft.EntityFrameworkCore;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;
using Xunit;

namespace TicketShield.UnitTests.Services;

public class PayoutReportApplierTests
{
    private readonly TicketShieldDbContext _dbContext;
    private readonly Mock<IPayoutRealtimeNotifier> _mockNotifier;
    private readonly Mock<IEmailService> _mockEmailService;
    private readonly Mock<IEmailTemplateService> _mockEmailTemplates;
    private readonly PayoutReportApplier _sut;

    public PayoutReportApplierTests()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(databaseName: $"PayoutReportApplierTests_{Guid.NewGuid()}")
            .Options;
        _dbContext = new TicketShieldDbContext(options);

        _mockNotifier = new Mock<IPayoutRealtimeNotifier>();
        _mockEmailService = new Mock<IEmailService>();
        _mockEmailTemplates = new Mock<IEmailTemplateService>();

        _mockEmailTemplates.Setup(t => t.GetSellerPayoutStatementEmailHtml(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<decimal>(),
            It.IsAny<decimal>(),
            It.IsAny<decimal>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>()))
            .Returns("<html><body>Mock Payout Statement Email</body></html>");

        _sut = new PayoutReportApplier(
            _dbContext,
            _mockNotifier.Object,
            _mockEmailService.Object,
            _mockEmailTemplates.Object);
    }

    [Theory]
    [InlineData(EscrowStatus.Releasing, EscrowStatus.Released)]
    [InlineData(EscrowStatus.RefundQueued, EscrowStatus.RefundQueued)]
    [InlineData(EscrowStatus.Refunded, EscrowStatus.Refunded)]
    public async Task ApplyAsync_WhenPayoutSucceeds_SendsSignalRAndStatementEmail(
        EscrowStatus initialStatus, EscrowStatus expectedStatus)
    {
        // Arrange
        var sellerId = Guid.NewGuid();
        var seller = new ShadowUser
        {
            Id = sellerId,
            Email = "seller@example.com",
            FullName = "Tran Duc Linh",
            PayoutBankCode = "MB",
            PayoutAccountNumber = "0329952127",
            PayoutAccountName = "TRAN DUC LINH"
        };
        _dbContext.ShadowUsers.Add(seller);

        var @event = new Event
        {
            Id = Guid.NewGuid(),
            Name = "Anh Trai Say Hi 2026",
            OrganizerId = Guid.NewGuid(),
            Venue = "My Dinh",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(7)
        };
        _dbContext.Events.Add(@event);

        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = @event.Id,
            TierName = "VIP Zone A",
            OriginalPrice = 2500000m
        };
        _dbContext.TicketTiers.Add(tier);

        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            SellerId = sellerId,
            EventId = @event.Id,
            TierId = tier.Id,
            OriginalTicketCode = "ATSH-VIP-888",
            OriginalPrice = 2500000m,
            ResalePrice = 2500000m,
            ListingStatus = ListingStatus.Sold,
            VerificationStatus = VerificationStatus.Verified
        };
        _dbContext.ResaleListings.Add(listing);

        var escrowId = Guid.NewGuid();
        var escrow = new EscrowTransaction
        {
            Id = escrowId,
            ListingId = listing.Id,
            SellerId = sellerId,
            BuyerId = Guid.NewGuid(),
            OriginalTicketPrice = 2500000m,
            TotalBuyerPaid = 2575000m,
            BuyerFee = 75000m,
            SellerFee = 75000m,
            NetSellerPayout = 2425000m,
            PaymentReference = "TSREF-PAYOUT-TEST",
            Status = initialStatus,
            InSettlementBuffer = initialStatus == EscrowStatus.Releasing
        };
        _dbContext.EscrowTransactions.Add(escrow);

        var payoutAmount = initialStatus == EscrowStatus.Releasing ? escrow.NetSellerPayout : 970_000m;
        if (initialStatus != EscrowStatus.Releasing)
        {
            _dbContext.Disputes.Add(new Dispute
            {
                Id = Guid.NewGuid(), EscrowId = escrowId, BuyerId = escrow.BuyerId,
                Status = DisputeStatus.Resolved, Resolution = DisputeResolution.RefundBuyer
            });
        }

        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(),
            EscrowId = escrowId,
            SellerId = sellerId,
            PayoutCode = "PO-TEST1234",
            Amount = payoutAmount,
            RecipientBankCode = "MB",
            RecipientAccountNumber = "0329952127",
            RecipientAccountName = "TRAN DUC LINH",
            Status = PayoutStatus.Processing
        };
        _dbContext.PayoutTransactions.Add(payout);

        await _dbContext.SaveChangesAsync();

        // Act
        var result = await _sut.ApplyAsync(escrowId, succeeded: true, bankReference: "FT26999888");

        // Assert
        Assert.True(result);

        // Verify DB updates
        var updatedEscrow = await _dbContext.EscrowTransactions.FindAsync(escrowId);
        Assert.NotNull(updatedEscrow);
        Assert.Equal(expectedStatus, updatedEscrow.Status);
        Assert.False(updatedEscrow.InSettlementBuffer);

        var updatedPayout = await _dbContext.PayoutTransactions.FirstOrDefaultAsync(p => p.EscrowId == escrowId);
        Assert.NotNull(updatedPayout);
        Assert.Equal(PayoutStatus.Success, updatedPayout.Status);
        Assert.Equal("FT26999888", updatedPayout.BankReferenceCode);

        // Verify SignalR Notifier called
        _mockNotifier.Verify(n => n.NotifyPayoutCompletedAsync(
            sellerId,
            escrowId,
            listing.Id,
            It.IsAny<object>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // Verify Email Sent
        _mockEmailService.Verify(e => e.SendEmailAsync(
            "seller@example.com",
            It.Is<string>(s => s.Contains("PO-TEST1234")),
            It.Is<string>(b => b.Contains("Mock Payout Statement Email")),
            It.IsAny<CancellationToken>()), Times.Once);

        _mockEmailTemplates.Verify(template => template.GetSellerPayoutStatementEmailHtml(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<decimal>(), It.IsAny<decimal>(), payoutAmount,
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    private async Task<(Guid EscrowId, PayoutTransaction Payout)> ReleasingOrder(int attempt = 0)
    {
        var sellerId = Guid.NewGuid();
        _dbContext.ShadowUsers.Add(new ShadowUser
        {
            Id = sellerId, Email = "seller@example.com", FullName = "Seller", PayoutBankCode = "MB",
            PayoutAccountNumber = "0329952127", PayoutAccountName = "SELLER"
        });
        _dbContext.ShadowUsers.Add(new ShadowUser { Id = Guid.NewGuid(), Email = "admin@example.com", FullName = "Admin", Role = UserRole.Admin, IsActive = true });
        _dbContext.ShadowUsers.Add(new ShadowUser { Id = Guid.NewGuid(), Email = "old-admin@example.com", FullName = "Old admin", Role = UserRole.Admin, IsActive = false });
        var ev = new Event { Id = Guid.NewGuid(), Name = "Show", OrganizerId = Guid.NewGuid(), Venue = "Hall", EventStartAt = DateTimeOffset.UtcNow.AddDays(7) };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 60_000m };
        _dbContext.Events.Add(ev);
        _dbContext.TicketTiers.Add(tier);
        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(), SellerId = sellerId, EventId = ev.Id, TierId = tier.Id,
            OriginalTicketCode = "ATSH-VIP-1", OriginalPrice = 60_000m, ResalePrice = 60_000m, ListingStatus = ListingStatus.Sold
        };
        _dbContext.ResaleListings.Add(listing);
        var escrowId = Guid.NewGuid();
        _dbContext.EscrowTransactions.Add(new EscrowTransaction
        {
            Id = escrowId, ListingId = listing.Id, SellerId = sellerId, BuyerId = Guid.NewGuid(),
            TotalBuyerPaid = 63_000m, NetSellerPayout = 54_000m, PaymentReference = "TSFAIL0001",
            Status = EscrowStatus.Releasing, RetryCount = attempt
        });
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(), EscrowId = escrowId, SellerId = sellerId, PayoutCode = "PO-FAIL0001",
            Amount = 54_000m, Status = PayoutStatus.Processing, RetryCount = attempt
        };
        _dbContext.PayoutTransactions.Add(payout);
        await _dbContext.SaveChangesAsync();
        return (escrowId, payout);
    }

    [Fact]
    public async Task ApplyAsync_WhenPayoutFails_KeepsTheRealReasonAndHoldsTheMoneyForRetry()
    {
        var (escrowId, _) = await ReleasingOrder();

        Assert.True(await _sut.ApplyAsync(new PayoutReport(escrowId, false, null, PayoutIdempotency.Key(escrowId, 0),
            "The bank did not answer after 3 attempts (timeout).")));

        var escrow = await _dbContext.EscrowTransactions.FindAsync(escrowId);
        var payout = await _dbContext.PayoutTransactions.SingleAsync(p => p.EscrowId == escrowId);
        Assert.Equal(EscrowStatus.Locked, escrow!.Status);
        Assert.False(escrow.InSettlementBuffer);
        Assert.Equal(PayoutStatus.Failed, payout.Status);
        Assert.Equal("The bank did not answer after 3 attempts (timeout).", payout.LastErrorMessage);
    }

    [Fact]
    public async Task ApplyAsync_WhenFailureHasNoReason_DoesNotClaimTheAccountIsInvalid()
    {
        var (escrowId, _) = await ReleasingOrder();

        Assert.True(await _sut.ApplyAsync(escrowId, succeeded: false, bankReference: null));

        var payout = await _dbContext.PayoutTransactions.SingleAsync(p => p.EscrowId == escrowId);
        Assert.Equal(PayoutReportApplier.UnknownFailureReason, payout.LastErrorMessage);
        Assert.DoesNotContain("Invalid bank account", payout.LastErrorMessage);
    }

    [Fact]
    public async Task ApplyAsync_FirstFailure_EmailsTheSellerAndEveryActiveAdmin()
    {
        var (escrowId, _) = await ReleasingOrder();

        await _sut.ApplyAsync(new PayoutReport(escrowId, false, null, PayoutIdempotency.Key(escrowId, 0), "Invalid bank account number: the bank rejected the account."));

        _mockEmailService.Verify(e => e.SendEmailAsync("seller@example.com",
            It.Is<string>(s => s.Contains("PO-FAIL0001")),
            It.Is<string>(b => b.Contains("the bank rejected the account") && b.Contains("every 60 minutes")),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockEmailService.Verify(e => e.SendEmailAsync("admin@example.com",
            It.Is<string>(s => s.Contains("PO-FAIL0001")), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockEmailService.Verify(e => e.SendEmailAsync("old-admin@example.com",
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyAsync_FailureOfARetry_DoesNotEmailAgain()
    {
        var (escrowId, _) = await ReleasingOrder(attempt: 2);

        Assert.True(await _sut.ApplyAsync(new PayoutReport(escrowId, false, null, PayoutIdempotency.Key(escrowId, 2), "Bank timeout")));

        _mockEmailService.Verify(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyAsync_ReportAboutAnOlderAttempt_IsIgnored()
    {
        var (escrowId, _) = await ReleasingOrder(attempt: 1);

        Assert.False(await _sut.ApplyAsync(new PayoutReport(escrowId, false, null, PayoutIdempotency.Key(escrowId, 0), "Bank timeout")));

        Assert.Equal(EscrowStatus.Releasing, (await _dbContext.EscrowTransactions.FindAsync(escrowId))!.Status);
        Assert.Equal(PayoutStatus.Processing, (await _dbContext.PayoutTransactions.SingleAsync(p => p.EscrowId == escrowId)).Status);
    }
}
