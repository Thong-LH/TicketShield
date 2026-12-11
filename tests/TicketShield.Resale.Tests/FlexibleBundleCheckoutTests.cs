using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

public sealed class FlexibleBundleCheckoutTests(ResaleFixture fixture) : IClassFixture<ResaleFixture>
{
    [Fact]
    public async Task PaymentForHistoricalOrder_TransfersSelectedTicketWhenOriginalCardWasAlreadySold()
    {
        await GateDemoCombo.StartLikeProduction(fixture, keepExistingData: true);
        using var scope = fixture.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var tickets = await db.ResaleListings.Where(l => l.BundleId == GateDemoCombo.Bundle)
            .OrderBy(l => l.Id).Select(l => l.Id).ToArrayAsync();
        Assert.Equal(2, tickets.Length);
        var card = tickets[0];
        var selected = tickets[1];
        var buyer = ResaleFixture.OtherSeller;
        var hold = await fixture.Post($"api/v1/resale-listings/{card}/hold",
            new { selectedListingIds = new[] { selected }, recipientEmail = "buyer@example.invalid" }, seller: buyer);
        Assert.True(hold.Status == HttpStatusCode.OK, hold.Body.ToString());
        var escrowId = hold.Body.GetProperty("data").GetProperty("escrowId").GetGuid();

        // Recreate the old stored order in the isolated fixture. Its item row still references the selected ticket.
        await db.EscrowTransactions.Where(e => e.Id == escrowId).ExecuteUpdateAsync(set => set.SetProperty(e => e.ListingId, card));
        await db.ResaleListings.Where(l => l.Id == card).ExecuteUpdateAsync(set => set.SetProperty(l => l.ListingStatus, ListingStatus.Sold));
        var status = await fixture.Get($"api/v1/resale-listings/{selected}/payment-status", buyer);
        Assert.True(status.Status == HttpStatusCode.OK, status.Body.ToString());
        Assert.Equal("Transacting", status.Body.GetProperty("data").GetProperty("listingStatus").GetString());
        var wrongTicket = await fixture.Post($"api/v1/resale-listings/{card}/simulate-payment", new { }, seller: buyer);
        Assert.Equal(HttpStatusCode.BadRequest, wrongTicket.Status);
        var paid = await fixture.Post($"api/v1/resale-listings/{selected}/simulate-payment", new { }, seller: buyer);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body.ToString());
        var payment = paid.Body.GetProperty("data");
        Assert.Equal("Locked", payment.GetProperty("escrowStatus").GetString());
        Assert.Equal(selected, payment.GetProperty("listingId").GetGuid());
        Assert.Equal(selected, await db.EscrowTransactions.Where(e => e.Id == escrowId).Select(e => e.ListingId).SingleAsync());
        Assert.Equal(ListingStatus.Sold, await db.ResaleListings.Where(l => l.Id == selected).Select(l => l.ListingStatus).SingleAsync());
    }

    [Fact]
    public async Task ConcurrentBuyers_ReserveOnlySelectedTickets_AndReleaseIndependently()
    {
        using var scope = fixture.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var pairId = Guid.Parse("bb111111-1111-1111-1111-111111111111");
        var tickets = await db.ResaleListings.Where(l => l.BundleId == pairId)
            .OrderBy(l => l.Id).Select(l => l.Id).ToArrayAsync();
        Assert.Equal(2, tickets.Length);
        var route = tickets[0];
        var second = tickets[1];
        var buyerA = ResaleFixture.OtherSeller;
        var buyerB = Guid.NewGuid();
        db.ShadowUsers.Add(new ShadowUser { Id = buyerB, FullName = "Buyer B", Email = "bundle-b@example.invalid" });
        await db.SaveChangesAsync();

        Task<(HttpStatusCode Status, JsonElement Body)> Hold(string buyer, Guid selected) =>
            fixture.Post($"api/v1/resale-listings/{route}/hold", new { selectedListingIds = new[] { selected } }, seller: buyer);

        var holds = await Task.WhenAll(Hold(buyerA, second), Hold(buyerB.ToString(), route));
        Assert.All(holds, result => Assert.True(result.Status == HttpStatusCode.OK, result.Body.ToString()));
        var orderA = holds[0].Body.GetProperty("data");
        var orderB = holds[1].Body.GetProperty("data");
        var escrowA = orderA.GetProperty("escrowId").GetGuid();
        var escrowB = orderB.GetProperty("escrowId").GetGuid();
        Assert.NotEqual(escrowA, escrowB);
        Assert.Equal(second, orderA.GetProperty("listingId").GetGuid());
        Assert.Equal(route, orderB.GetProperty("listingId").GetGuid());
        Assert.Equal(second, await db.EscrowTransactionListings.Where(l => l.EscrowId == escrowA).Select(l => l.ListingId).SingleAsync());
        Assert.Equal(route, await db.EscrowTransactionListings.Where(l => l.EscrowId == escrowB).Select(l => l.ListingId).SingleAsync());
        var crossStatus = await fixture.Get($"api/v1/resale-listings/{route}/payment-status", buyerA);
        Assert.Equal(HttpStatusCode.Forbidden, crossStatus.Status);

        var release = await fixture.Post($"api/v1/resale-listings/{second}/release-hold", new { }, seller: buyerA);
        Assert.True(release.Status == HttpStatusCode.OK, release.Body.ToString());
        Assert.Equal("Verified", release.Body.GetProperty("data").GetProperty("listingStatus").GetString());
        Assert.Equal(EscrowStatus.Pending, await db.EscrowTransactions.Where(e => e.Id == escrowB).Select(e => e.Status).SingleAsync());
        var renewedA = await Hold(buyerA, second);
        Assert.True(renewedA.Status == HttpStatusCode.OK, renewedA.Body.ToString());
        var activeA = renewedA.Body.GetProperty("data").GetProperty("escrowId").GetGuid();

        // Expire only buyer B's deadline in the disposable database, then run the production worker once.
        await db.EscrowTransactions.Where(e => e.Id == escrowB)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.UnlockAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var expiry = new ExpiredHoldReleaseWorker(fixture.Core.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExpiredHoldReleaseWorker>.Instance);
        await expiry.ReleaseExpiredHoldsAsync();
        Assert.Equal(EscrowStatus.Expired, await db.EscrowTransactions.Where(e => e.Id == escrowB).Select(e => e.Status).SingleAsync());
        Assert.Equal(EscrowStatus.Pending, await db.EscrowTransactions.Where(e => e.Id == activeA).Select(e => e.Status).SingleAsync());
        Assert.Equal(ListingStatus.Transacting, await db.ResaleListings.Where(l => l.Id == second).Select(l => l.ListingStatus).SingleAsync());
        Assert.Equal(ListingStatus.Verified, await db.ResaleListings.Where(l => l.Id == route).Select(l => l.ListingStatus).SingleAsync());

        var releaseA = await fixture.Post($"api/v1/resale-listings/{second}/release-hold", new { }, seller: buyerA);
        Assert.Equal(HttpStatusCode.OK, releaseA.Status);
        var competing = await Task.WhenAll(Hold(buyerA, second), Hold(buyerB.ToString(), second));
        Assert.Single(competing, result => result.Status == HttpStatusCode.OK);
        Assert.Single(competing, result => result.Status == HttpStatusCode.UnprocessableEntity);
        Assert.Equal(1, await db.EscrowTransactions.CountAsync(e => e.BundleId == pairId && e.Status == EscrowStatus.Pending));
    }
}
