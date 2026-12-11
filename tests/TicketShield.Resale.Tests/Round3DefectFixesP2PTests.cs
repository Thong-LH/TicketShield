using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// Round 3 defects found on the deployed system, run end to end against the real organizer workflow:
/// ADM-15 (a suspended seller's tickets stayed locked at the organizer) and LST-19 (the resale cutoff did not
/// expire listings, did not stop publishing, and left expired listings' tickets locked).
/// </summary>
public sealed class Round3DefectFixesP2PTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    [Fact]
    public async Task Suspending_a_seller_unlists_the_listing_and_unlocks_the_organizer_ticket()
    {
        var (listingId, ticket) = await PublishAsync();
        Assert.Equal("LOCKED_FOR_RESALE", await OrganizerTicketStatus(ticket));

        await SetSellerActive(false);
        try
        {
            using var scope = f.Core.Services.CreateScope();
            var result = await SellerSuspension.UnlistAsync(
                scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>(),
                scope.ServiceProvider.GetRequiredService<ITicketVerificationService>(),
                Guid.Parse(ResaleFixture.Seller),
                scope.ServiceProvider.GetRequiredService<ILogger<Round3DefectFixesP2PTests>>(),
                CancellationToken.None);

            // The fixture's seed listings have no organizer binding in this test database; only ours matters.
            Assert.DoesNotContain(ticket, result.OrganizerFailures);
            Assert.Equal("Cancelled", await ListingStatus(listingId));
            Assert.Equal("VALID", await OrganizerTicketStatus(ticket));
        }
        finally
        {
            await SetSellerActive(true);
        }
    }

    [Fact]
    public async Task Suspending_again_gives_back_a_ticket_left_locked_by_an_earlier_suspension()
    {
        var (listingId, ticket) = await PublishAsync();
        // What the deployed system left behind: the listing was taken down but the organizer ticket stayed locked.
        await f.Sql(f.Database.CoreConnection, "UPDATE resale_listings SET listing_status='Cancelled' WHERE id=@id", ("id", listingId));
        Assert.Equal("LOCKED_FOR_RESALE", await OrganizerTicketStatus(ticket));

        await SetSellerActive(false);
        try
        {
            using var scope = f.Core.Services.CreateScope();
            var result = await SellerSuspension.UnlistAsync(
                scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>(),
                scope.ServiceProvider.GetRequiredService<ITicketVerificationService>(),
                Guid.Parse(ResaleFixture.Seller),
                scope.ServiceProvider.GetRequiredService<ILogger<Round3DefectFixesP2PTests>>(),
                CancellationToken.None);

            Assert.DoesNotContain(ticket, result.OrganizerFailures);
            Assert.Equal("Cancelled", await ListingStatus(listingId));
            Assert.Equal("VALID", await OrganizerTicketStatus(ticket));
        }
        finally
        {
            await SetSellerActive(true);
        }
    }

    [Fact]
    public async Task Suspending_again_gives_back_a_ticket_whose_late_payment_was_refunded()
    {
        var (listingId, ticket) = await PublishAsync();
        // Production case ATSH-R3-05: a buyer paid after the hold ended, the money went back (TC-PAY-12), the listing
        // stayed on sale and was then taken down by a suspension that left the organizer ticket locked.
        var hold = await f.Post($"api/v1/resale-listings/{listingId}/hold", new { }, seller: ResaleFixture.OtherSeller);
        Assert.Equal(System.Net.HttpStatusCode.OK, hold.Status);
        await f.Sql(f.Database.CoreConnection, "UPDATE escrow_transactions SET status='Refunded' WHERE listing_id=@id", ("id", listingId));
        await f.Sql(f.Database.CoreConnection, "UPDATE resale_listings SET listing_status='Cancelled' WHERE id=@id", ("id", listingId));
        Assert.Equal("LOCKED_FOR_RESALE", await OrganizerTicketStatus(ticket));

        await SetSellerActive(false);
        try
        {
            using var scope = f.Core.Services.CreateScope();
            var result = await SellerSuspension.UnlistAsync(
                scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>(),
                scope.ServiceProvider.GetRequiredService<ITicketVerificationService>(),
                Guid.Parse(ResaleFixture.Seller),
                scope.ServiceProvider.GetRequiredService<ILogger<Round3DefectFixesP2PTests>>(),
                CancellationToken.None);

            Assert.DoesNotContain(ticket, result.OrganizerFailures);
            Assert.Equal("VALID", await OrganizerTicketStatus(ticket));
        }
        finally
        {
            await SetSellerActive(true);
        }
    }

    [Fact]
    public async Task At_the_resale_cutoff_an_on_sale_listing_expires_and_its_ticket_is_unlocked()
    {
        var (listingId, ticket) = await PublishAsync();
        try
        {
            await MoveEventStart(TimeSpan.FromHours(1)); // inside the default 2-hour cutoff

            var worker = new ResaleCutoffExpiryWorker(
                f.Core.Services.GetRequiredService<IServiceScopeFactory>(),
                f.Core.Services.GetRequiredService<ILogger<ResaleCutoffExpiryWorker>>());
            var (expired, unlocked) = await worker.RunOnceAsync();

            Assert.True(expired >= 1);
            Assert.True(unlocked >= 1);
            Assert.Equal("Expired", await ListingStatus(listingId));
            Assert.Equal("VALID", await OrganizerTicketStatus(ticket));
            Assert.DoesNotContain(listingId.ToString(), await f.Http.GetStringAsync("api/resale-listings"));

            // A second pass changes nothing and does not fail.
            var again = await worker.RunOnceAsync();
            Assert.Equal(0, again.Expired);
            Assert.Equal("Expired", await ListingStatus(listingId));
        }
        finally
        {
            await MoveEventStart(TimeSpan.FromDays(15));
        }
    }

    [Fact]
    public async Task Publishing_after_the_cutoff_is_refused_even_if_the_stored_deadline_is_later()
    {
        var ticket = await f.Ticket(price: 2_500_000m);
        var (verificationId, otp) = await f.Start(ticket);
        var confirmed = await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        try
        {
            // The organizer's stored deadline is still days away, but the event now starts inside the cutoff.
            await MoveEventStart(TimeSpan.FromHours(1), resaleDeadline: DateTimeOffset.UtcNow.AddDays(10));

            var published = await f.Post("api/resale-listings", new { verificationId, resalePrice = 2_000_000, isPrivate = false });

            Assert.NotEqual(HttpStatusCode.OK, published.Status);
            Assert.Contains("EVENT_NOT_AVAILABLE", published.Body.ToString());
        }
        finally
        {
            await MoveEventStart(TimeSpan.FromDays(15));
        }
    }

    [Fact]
    public async Task A_seller_can_take_down_an_expired_listing_and_get_the_ticket_back()
    {
        var (listingId, ticket) = await PublishAsync();
        // An older path (hold released after the cutoff) left listings Expired with the ticket still locked.
        await f.Sql(f.Database.CoreConnection, "UPDATE resale_listings SET listing_status='Expired' WHERE id=@id", ("id", listingId));
        Assert.Equal("LOCKED_FOR_RESALE", await OrganizerTicketStatus(ticket));

        var cancelled = await f.Post($"api/v1/resale-listings/{listingId}/cancel", new { });

        Assert.Equal(HttpStatusCode.OK, cancelled.Status);
        Assert.Equal("Cancelled", await ListingStatus(listingId));
        Assert.Equal("VALID", await OrganizerTicketStatus(ticket));
    }

    private async Task<(Guid ListingId, string Ticket)> PublishAsync()
    {
        var ticket = await f.Ticket(price: 2_500_000m);
        var (verificationId, otp) = await f.Start(ticket);
        var confirmed = await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        var published = await f.Post("api/resale-listings", new { verificationId, resalePrice = 2_000_000, isPrivate = false });
        Assert.True(published.Status == HttpStatusCode.OK, published.Body.ToString());
        return (published.Body.GetProperty("data").GetProperty("listingId").GetGuid(), ticket);
    }

    private async Task SetSellerActive(bool active)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var seller = await db.ShadowUsers.SingleAsync(u => u.Id == Guid.Parse(ResaleFixture.Seller));
        seller.IsActive = active;
        await db.SaveChangesAsync();
    }

    private async Task MoveEventStart(TimeSpan fromNow, DateTimeOffset? resaleDeadline = null)
    {
        var start = DateTimeOffset.UtcNow.Add(fromNow);
        await f.Sql(
            f.Database.CoreConnection,
            "UPDATE events SET event_start_at=@start, event_end_at=@end, resale_deadline=@deadline WHERE id=@id",
            ("start", start), ("end", start.AddHours(3)),
            ("deadline", resaleDeadline ?? start.AddHours(-2)),
            ("id", Guid.Parse(ResaleFixture.Event)));
    }

    private async Task<string?> ListingStatus(Guid listingId) =>
        (string?)await f.Sql(f.Database.CoreConnection, "SELECT listing_status FROM resale_listings WHERE id=@id", ("id", listingId));

    private async Task<string?> OrganizerTicketStatus(string code) =>
        (string?)await f.Sql(f.Database.MockConnection, "SELECT status FROM mock_tickets WHERE ticket_code=@code", ("code", code));
}
