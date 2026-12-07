using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessTicketUsedWebhook;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

public sealed class ComboTicketDisputeFlowTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    [Fact]
    public async Task After_scanning_one_ticket_the_buyer_can_report_the_other_and_the_seller_is_paid_for_the_scanned_one()
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        await GateDemoCombo.LinkBanksInIdentityOnly(f);
        var order = await GateDemoCombo.Buy(f);
        Assert.Equal(EscrowStatus.Locked, order.Status);
        var codes = order.NewTicketCode!.Split(',');

        await Scan(codes[0]);
        Assert.Equal("Locked", await StatusOf(order.Id));

        var report = await f.Post("api/v1/disputes",
            new { escrowId = order.Id, reason = "Gate rejected this ticket", reasonCode = 0, ticketCodes = new[] { codes[1] } },
            seller: ResaleFixture.OtherSeller);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body.ToString());

        Assert.Equal("Releasing", await StatusOf(order.Id));
        Assert.Equal("90000.00|" + GateDemoCombo.SellerAccount, await f.Sql(f.Database.CoreConnection,
            "SELECT amount || '|' || recipient_account_number FROM payout_transactions WHERE escrow_id=@id", ("id", order.Id)));
        Assert.Equal("Disputed|157500.00|135000.00|" + codes[1], await f.Sql(f.Database.CoreConnection,
            "SELECT e.status || '|' || e.total_buyer_paid || '|' || e.net_seller_payout || '|' || e.new_ticket_code FROM disputes d JOIN escrow_transactions e ON e.id=d.escrow_id WHERE e.payment_reference=@r",
            ("r", order.PaymentReference + "-1")));
        Assert.Equal(262_500m, await f.Sql(f.Database.CoreConnection,
            "SELECT sum(total_buyer_paid) FROM escrow_transactions WHERE payment_reference LIKE @r", ("r", order.PaymentReference + "%")));

        // The wallet shows the scanned ticket and the reported ticket as two separate passes.
        var wallet = await f.Get("api/v1/resale-listings/my-purchased-tickets", ResaleFixture.OtherSeller);
        var passes = wallet.Body.GetProperty("data").EnumerateArray()
            .Where(p => codes.Contains(p.GetProperty("ticketPassCode").GetString()))
            .ToDictionary(p => p.GetProperty("ticketPassCode").GetString()!, p => p.GetProperty("status").GetString());
        Assert.Equal("USED", passes[codes[0]]);
        Assert.Equal("DISPUTED", passes[codes[1]]);

        // Scanning the reported ticket later must not release its frozen money.
        await Scan(codes[1]);
        Assert.Equal("Disputed", await f.Sql(f.Database.CoreConnection,
            "SELECT status FROM escrow_transactions WHERE payment_reference=@r", ("r", order.PaymentReference + "-1")));
    }

    [Fact]
    public async Task Reported_combo_ticket_refunds_exactly_the_fee_the_buyer_paid_for_it()
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        await GateDemoCombo.LinkBanksInIdentityOnly(f);
        // A7: buyer fee 5% with a 10,000 minimum. 100,000 -> 10,000 and 150,000 -> 10,000 (not 7,500).
        await SetMinimumBuyerFee(10_000m);
        try
        {
            var order = await GateDemoCombo.Buy(f);
            Assert.Equal(20_000m, order.BuyerFee);
            Assert.Equal("10000.00|10000.00", await f.Sql(f.Database.CoreConnection,
                "SELECT string_agg(buyer_fee::text, '|' ORDER BY buyer_fee) FROM escrow_transaction_listings WHERE escrow_id=@id", ("id", order.Id)));
            var codes = order.NewTicketCode!.Split(',');

            var report = await f.Post("api/v1/disputes",
                new { escrowId = order.Id, reason = "Gate rejected this ticket", reasonCode = 0, ticketCodes = new[] { codes[1] } },
                seller: ResaleFixture.OtherSeller);
            Assert.True(report.Status == HttpStatusCode.OK, report.Body.ToString());

            // The reported 150,000 ticket carries the 10,000 fee the buyer paid for it (a price share would be 12,000).
            Assert.Equal("160000.00|10000.00|135000.00", await f.Sql(f.Database.CoreConnection,
                "SELECT total_buyer_paid || '|' || buyer_fee || '|' || net_seller_payout FROM escrow_transactions WHERE payment_reference=@r",
                ("r", order.PaymentReference + "-1")));
            Assert.Equal("110000.00|10000.00", await f.Sql(f.Database.CoreConnection,
                "SELECT total_buyer_paid || '|' || buyer_fee FROM escrow_transactions WHERE id=@id", ("id", order.Id)));

            // Orders made before the fees were stored are filled by price share, adding up to each order's fees.
            await f.Sql(f.Database.CoreConnection,
                "UPDATE escrow_transaction_listings SET buyer_fee=NULL, seller_fee=NULL WHERE escrow_id IN (SELECT id FROM escrow_transactions WHERE payment_reference LIKE @r)",
                ("r", order.PaymentReference + "%"));
            await f.Sql(f.Database.CoreConnection,
                TicketShield.Infrastructure.Persistence.Migrations.StoreTicketFeesOnOrderLinks.BackfillSql);
            Assert.Equal(0L, await f.Sql(f.Database.CoreConnection, """
                SELECT count(*) FROM escrow_transactions e
                CROSS JOIN LATERAL (SELECT sum(buyer_fee) AS b, sum(seller_fee) AS s
                                    FROM escrow_transaction_listings WHERE escrow_id = e.id) links
                WHERE e.payment_reference LIKE @r AND (links.b IS DISTINCT FROM e.buyer_fee OR links.s IS DISTINCT FROM e.seller_fee)
                """, ("r", order.PaymentReference + "%")));
        }
        finally
        {
            await SetMinimumBuyerFee(0m);
        }
    }

    private async Task SetMinimumBuyerFee(decimal amount)
    {
        await f.Sql(f.Database.CoreConnection,
            "UPDATE system_settings SET setting_value=@v WHERE setting_key='ResaleFee_MinBuyerFee'",
            ("v", amount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        f.Core.Services.GetRequiredService<IMemoryCache>().Remove(
            TicketShield.Infrastructure.Services.DynamicResaleFeeCalculator.FeeConfigCacheKey);
    }

    private async Task Scan(string code)
    {
        using var scope = f.Core.Services.CreateScope();
        var handler = new ProcessTicketUsedWebhookCommandHandler(
            scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
            scope.ServiceProvider.GetRequiredService<IEscrowPayoutSettler>());
        await handler.Handle(new ProcessTicketUsedWebhookCommand(new OrganizerTicketUsedWebhookRequest { TicketCode = code }), CancellationToken.None);
    }

    private async Task<string?> StatusOf(Guid escrowId) =>
        (string?)await f.Sql(f.Database.CoreConnection, "SELECT status FROM escrow_transactions WHERE id=@id", ("id", escrowId));
}
