using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// Money coming in from SePay, on the test Postgres: concurrent calls for one order (D5) and, with the
/// incoming-money ledger (BR-E07), every kind of transfer that does not simply pay one open order.
/// The organizer transfer is the handler's local fallback (no gRPC), so these tests are about money only.
/// </summary>
public sealed class IncomingMoneyTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    [Fact]
    public async Task Two_webhooks_for_one_order_at_the_same_moment_lock_it_once()
    {
        var order = await NewOpenOrder();

        // The same bank transfer delivered several times at once (SePay retries) plus a second transfer.
        var calls = Enumerable.Range(0, 6).Select(i => Pay(order.PaymentReference!, order.TotalBuyerPaid,
            bankReference: i < 5 ? "FT" + order.Id.ToString("N")[..10] : "FT2" + order.Id.ToString("N")[..9])).ToList();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, results.Count(r => r.Data!.EscrowStatus == nameof(EscrowStatus.Locked) && !r.Data.IsIdempotentDuplicate));
        var saved = await Order(order.Id);
        Assert.Equal(EscrowStatus.Locked, saved.Status);
        Assert.Equal(1L, (long)(await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM tickets WHERE previous_ticket_id = (SELECT ticket_id FROM resale_listings WHERE id=@l)",
            ("l", order.ListingId)))!);
    }

    internal async Task<ApiResponse<ProcessSePayWebhookResponse>> Pay(
        string content, decimal amount, string bankReference, string? transactionDate = null)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var handler = new ProcessSePayWebhookCommandHandler(db);
        return await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
        {
            Id = Random.Shared.NextInt64(1, long.MaxValue),
            Gateway = "TEST", TransferType = "in", TransferAmount = amount, Content = content,
            ReferenceCode = bankReference, TransactionDate = transactionDate
        }), CancellationToken.None);
    }

    /// <summary>A new listing of 60,000 held by the other test user: the buyer owes 63,000.</summary>
    internal async Task<EscrowTransaction> NewOpenOrder(DateTimeOffset? holdUntil = null)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var now = DateTimeOffset.UtcNow;
        var code = "INC-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(), EventId = Guid.Parse(ResaleFixture.Event), TierId = Guid.Parse(ResaleFixture.Tier),
            CurrentOwnerId = Guid.Parse(ResaleFixture.Seller), TicketCode = code, OriginalPrice = 60_000m,
            Status = TicketStatus.LockedForResale, CreatedAt = now, UpdatedAt = now
        };
        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ticket.EventId, TierId = ticket.TierId, SellerId = Guid.Parse(ResaleFixture.Seller),
            TicketId = ticket.Id, OriginalTicketCode = code, OriginalPrice = 60_000m, ResalePrice = 60_000m,
            ListingStatus = ListingStatus.Transacting, CreatedAt = now, UpdatedAt = now
        };
        var id = Guid.NewGuid();
        var order = new EscrowTransaction
        {
            Id = id, ListingId = listing.Id, BuyerId = Guid.Parse(ResaleFixture.OtherSeller), SellerId = listing.SellerId,
            OriginalTicketPrice = 60_000m, BuyerFee = 3_000m, SellerFee = 6_000m, TotalBuyerPaid = 63_000m, NetSellerPayout = 54_000m,
            PaymentReference = "TS" + id.ToString("N")[..8].ToUpperInvariant(), Status = EscrowStatus.Pending,
            UnlockAt = holdUntil ?? now.AddMinutes(10), CreatedAt = now, UpdatedAt = now
        };
        db.Tickets.Add(ticket);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(order);
        db.EscrowTransactionListings.Add(new EscrowTransactionListing { EscrowId = id, ListingId = listing.Id });
        await db.SaveChangesAsync();
        return order;
    }

    internal async Task<EscrowTransaction> Order(Guid id)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == id);
    }
}
