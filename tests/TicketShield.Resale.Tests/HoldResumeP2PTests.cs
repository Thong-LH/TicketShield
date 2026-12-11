using System.Net;
using System.Text.Json;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// TC-PAY-15: a buyer who left the payment screen while holding a ticket can find that hold again on the
/// marketplace and go back to payment. Holding again keeps the amount and payment code, extends the hold
/// once, and says so.
/// </summary>
public sealed class HoldResumeP2PTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private const string Buyer = ResaleFixture.OtherSeller;

    [Fact]
    public async Task Marketplace_marks_the_hold_only_for_the_buyer_holding_it()
    {
        var listingId = await PublishPublicListingAsync();
        var hold = await f.Post($"api/v1/resale-listings/{listingId}/hold", new { }, seller: Buyer);
        Assert.Equal(HttpStatusCode.OK, hold.Status);

        Assert.True(IsHeldByMe(await f.Get("api/resale-listings?size=500", Buyer), listingId));
        Assert.False(IsHeldByMe(await f.Get("api/resale-listings?size=500", ResaleFixture.Seller), listingId));

        using var guest = JsonDocument.Parse(await f.Http.GetStringAsync("api/resale-listings?size=500"));
        Assert.False(IsHeldByMe((HttpStatusCode.OK, guest.RootElement), listingId));
    }

    [Fact]
    public async Task Holding_again_extends_once_with_the_same_amount_and_code_and_says_so()
    {
        var listingId = await PublishPublicListingAsync();

        var first = await f.Post($"api/v1/resale-listings/{listingId}/hold", new { }, seller: Buyer);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        var firstData = first.Body.GetProperty("data");
        Assert.False(firstData.GetProperty("isRenewal").GetBoolean());
        Assert.StartsWith("Ticket reserved successfully", first.Body.GetProperty("message").GetString());

        var second = await f.Post($"api/v1/resale-listings/{listingId}/hold", new { }, seller: Buyer);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        var secondData = second.Body.GetProperty("data");
        Assert.True(secondData.GetProperty("isRenewal").GetBoolean());
        Assert.True(secondData.GetProperty("holdExtended").GetBoolean());
        Assert.Equal(1, secondData.GetProperty("holdExtensionCount").GetInt32());
        Assert.Equal(firstData.GetProperty("paymentReference").GetString(), secondData.GetProperty("paymentReference").GetString());
        Assert.Equal(firstData.GetProperty("totalBuyerPaid").GetDecimal(), secondData.GetProperty("totalBuyerPaid").GetDecimal());
        Assert.Equal(
            "Hold extended (1 of 1). The amount and payment code stay the same. It cannot be extended again.",
            second.Body.GetProperty("message").GetString());

        var third = await f.Post($"api/v1/resale-listings/{listingId}/hold", new { }, seller: Buyer);
        Assert.Equal(HttpStatusCode.OK, third.Status);
        var thirdData = third.Body.GetProperty("data");
        Assert.True(thirdData.GetProperty("isRenewal").GetBoolean());
        Assert.False(thirdData.GetProperty("holdExtended").GetBoolean());
        Assert.Equal(1, thirdData.GetProperty("holdExtensionCount").GetInt32());
        Assert.Equal(firstData.GetProperty("paymentReference").GetString(), thirdData.GetProperty("paymentReference").GetString());
        // The end time is not moved again (the database keeps microseconds, so compare to the millisecond).
        Assert.Equal(
            secondData.GetProperty("unlockAt").GetDateTimeOffset().ToUnixTimeMilliseconds(),
            thirdData.GetProperty("unlockAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.StartsWith("This hold cannot be extended any more.", third.Body.GetProperty("message").GetString());
    }

    private static bool IsHeldByMe((HttpStatusCode Status, JsonElement Body) page, Guid listingId)
    {
        Assert.Equal(HttpStatusCode.OK, page.Status);
        foreach (var item in page.Body.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("listingId").GetGuid() == listingId)
                return item.GetProperty("isHeldByMe").GetBoolean();
        }
        throw new Xunit.Sdk.XunitException($"Listing {listingId} is not on the marketplace.");
    }

    private async Task<Guid> PublishPublicListingAsync()
    {
        var ticket = await f.Ticket(price: 2_500_000m);
        var (verificationId, otp) = await f.Start(ticket);
        var confirmed = await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);

        var published = await f.Post("api/resale-listings", new { verificationId, resalePrice = 2_000_000, isPrivate = false });
        Assert.Equal(HttpStatusCode.OK, published.Status);
        return published.Body.GetProperty("data").GetProperty("listingId").GetGuid();
    }
}
