using System.Net;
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
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_bank_code='VCB', payout_account_number='123456789', payout_account_name='TEST' WHERE id IN (@a, @b)",
            ("a", Guid.Parse(ResaleFixture.Seller)), ("b", Guid.Parse(ResaleFixture.OtherSeller)));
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
        Assert.Equal(90_000m, await f.Sql(f.Database.CoreConnection,
            "SELECT amount FROM payout_transactions WHERE escrow_id=@id", ("id", order.Id)));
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
