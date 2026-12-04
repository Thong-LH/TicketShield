using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Entities;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

/// <summary>C5 (cash-flow review 2/12): amounts printed in the buyer's emails.</summary>
public class BuyerEmailAmountTests
{
    private static (List<IssuedTicket> tickets, List<ResaleListing> listings) Combo(params decimal[] prices)
    {
        var listings = prices.Select(p => new ResaleListing { Id = Guid.NewGuid(), ResalePrice = p }).ToList();
        var tickets = listings.Select((l, i) => new IssuedTicket(l.Id, $"NEW-{i}", $"QR-{i}", null)).ToList();
        return (tickets, listings);
    }

    [Fact]
    public void Each_combo_email_shows_its_own_share_and_the_shares_add_up_to_what_was_paid()
    {
        var (tickets, listings) = Combo(63_000m, 63_000m, 63_000m);

        var shares = OrderTransferCompleter.TicketShares(198_450m, tickets, listings);

        Assert.Equal([66_150m, 66_150m, 66_150m], shares);
        Assert.Equal(198_450m, shares.Sum());
    }

    [Fact]
    public void Uneven_prices_split_by_price_and_the_last_ticket_takes_the_rounding()
    {
        var (tickets, listings) = Combo(100_000m, 100_000m, 100_001m);

        var shares = OrderTransferCompleter.TicketShares(100_000m, tickets, listings);

        Assert.Equal(100_000m, shares.Sum());
        Assert.Equal(33_333m, shares[0]);
    }

    [Fact]
    public void A_single_ticket_shows_the_whole_amount()
    {
        var (tickets, listings) = Combo(500_000m);

        Assert.Equal([525_000m], OrderTransferCompleter.TicketShares(525_000m, tickets, listings));
    }

    [Fact]
    public void Late_payment_email_names_the_refund_the_worker_will_send()
    {
        var html = ProcessSePayWebhookCommandHandler.LatePaymentEmailHtml("An", "TS1A2B3C4D", 550_000m, 550_000m);

        Assert.Contains("We received 550,000 VNĐ", html);
        Assert.Contains("refunding everything we received, 550,000 VNĐ", html);
        Assert.DoesNotContain("you sent above it", html);
    }

    [Fact]
    public void Late_payment_email_says_what_happens_to_money_sent_above_the_order_amount()
    {
        var html = ProcessSePayWebhookCommandHandler.LatePaymentEmailHtml("<b>An</b>", "TS1A2B3C4D", 600_000m, 550_000m);

        Assert.Contains("refunding everything we received, 600,000 VNĐ", html);
        Assert.Contains("plus 50,000 VNĐ you sent above it", html);
        Assert.Contains("&lt;b&gt;An&lt;/b&gt;", html);
    }

    [Theory]
    [InlineData("2026-12-03 10:15:00", "2026-12-03T03:15:00Z")]
    [InlineData("2026-12-03T10:15:00+07:00", "2026-12-03T03:15:00Z")]
    [InlineData("2026-12-03T03:15:00Z", "2026-12-03T03:15:00Z")]
    public void Bank_time_is_read_as_Vietnam_time_and_kept_in_UTC(string text, string utc)
    {
        var time = ProcessSePayWebhookCommandHandler.BankTime(text);

        Assert.Equal(DateTimeOffset.Parse(utc), time);
        Assert.Equal(TimeSpan.Zero, time!.Value.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a date")]
    public void Missing_bank_time_is_null(string? text) =>
        Assert.Null(ProcessSePayWebhookCommandHandler.BankTime(text));
}
