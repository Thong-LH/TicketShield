using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.Gate;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

public sealed class ComboTicketDisputeFlowTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_scanning_one_ticket_the_buyer_can_report_the_other_and_the_seller_is_paid_for_the_scanned_one(bool approve)
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_bank_code='VCB', payout_account_number='123456789', payout_account_name='TEST' WHERE id IN (@a, @b)",
            ("a", Guid.Parse(ResaleFixture.Seller)), ("b", Guid.Parse(ResaleFixture.OtherSeller)));
        var order = await GateDemoCombo.Buy(f);
        Assert.Equal(EscrowStatus.Locked, order.Status);
        var codes = order.NewTicketCode!.Split(',');

        Assert.Equal(GateScanResults.Success, await Scan(codes[0]));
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

        if (!approve)
        {
            // Scanning the reported ticket later must not release its frozen money.
            Assert.Equal(GateScanResults.Success, await Scan(codes[1]));
            Assert.Equal("Disputed", await f.Sql(f.Database.CoreConnection,
                "SELECT status FROM escrow_transactions WHERE payment_reference=@r", ("r", order.PaymentReference + "-1")));
            return;
        }

        var disputeId = report.Body.GetProperty("data").GetProperty("disputeId").GetGuid();
        var resolution = await f.Post($"api/v1/disputes/{disputeId}/resolution",
            new { decision = DisputeDecision.Approve, reason = "Refund only the reported ticket" },
            seller: Guid.NewGuid().ToString(), role: "Admin");
        Assert.True(resolution.Status == HttpStatusCode.OK, resolution.Body.ToString());
        Task<object?> RefundRecord() => f.Sql(f.Database.CoreConnection,
            "SELECT e.status || '|' || d.refund_amount FROM disputes d JOIN escrow_transactions e ON e.id=d.escrow_id WHERE d.id=@id",
            ("id", disputeId));
        Assert.Equal("RefundQueued|157500.00", await RefundRecord());
        Assert.Equal(90_000m, await f.Sql(f.Database.CoreConnection,
            "SELECT amount FROM payout_transactions WHERE escrow_id=@id", ("id", order.Id)));
        Assert.Equal(1L, await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM payout_transactions WHERE escrow_id=@id OR escrow_id=(SELECT escrow_id FROM disputes WHERE id=@d)",
            ("id", order.Id), ("d", disputeId)));

        Assert.Equal(GateScanResults.Revoked, await Scan(codes[1]));
        Assert.Equal("USED", await f.Sql(f.Database.MockConnection,
            "SELECT status FROM mock_tickets WHERE ticket_code=@c", ("c", codes[0])));

        var updatedWallet = await f.Get("api/v1/resale-listings/my-purchased-tickets", ResaleFixture.OtherSeller);
        var updatedPasses = updatedWallet.Body.GetProperty("data").EnumerateArray().ToList();
        var revokedPass = Assert.Single(updatedPasses, p =>
            p.GetProperty("disputeId").ValueKind == JsonValueKind.String &&
            p.GetProperty("disputeId").GetGuid() == disputeId);
        Assert.Equal("CANCELLED", revokedPass.GetProperty("status").GetString());
        Assert.Equal(string.Empty, revokedPass.GetProperty("qrCodeData").GetString());
        Assert.Contains(updatedPasses, p => p.GetProperty("ticketPassCode").GetString() == codes[0]);

        using var coreScope = f.Core.Services.CreateScope();
        var dbOptions = coreScope.ServiceProvider.GetRequiredService<DbContextOptions<TicketShieldDbContext>>();
        using var refundServices = new ServiceCollection()
            .AddScoped<ITicketShieldDbContext>(_ => new TicketShieldDbContext(dbOptions))
            .BuildServiceProvider();
        var simulatedRefund = new SimulatedRefundWorker(refundServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SimulatedRefundWorker>.Instance);
        Assert.Equal(1, await simulatedRefund.ProcessQueuedAsync(CancellationToken.None));
        Assert.Equal(0, await simulatedRefund.ProcessQueuedAsync(CancellationToken.None));
        Assert.Equal("Refunded|157500.00", await RefundRecord());
    }

    private async Task<string?> Scan(string code)
    {
        using var response = await f.MockHttp.PostAsJsonAsync("api/organizer/gate/scan",
            new { scanId = Guid.NewGuid().ToString(), ticketCode = code });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return result.GetProperty("result").GetString();
    }

    private async Task<string?> StatusOf(Guid escrowId) =>
        (string?)await f.Sql(f.Database.CoreConnection, "SELECT status FROM escrow_transactions WHERE id=@id", ("id", escrowId));
}
