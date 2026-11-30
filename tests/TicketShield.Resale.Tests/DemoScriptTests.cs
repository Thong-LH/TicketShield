using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.Data;
using MockOrganizer.API.Gate;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessTicketUsedWebhook;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>The team's defense demo, run on the freshly reset demo data with the production ticket mappings.</summary>
public sealed class DemoScriptTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid MarketEvent = Guid.Parse("e1111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task Single_ticket_is_paid_out_by_the_gate_scan()
    {
        await ResetDemoData();

        var order = await GateDemoCombo.Buy(f, await ListingOf("ATSH-GA-999"), buyAsBundle: false);
        Assert.Equal(EscrowStatus.Locked, order.Status);
        Assert.NotNull(order.UnlockAt);

        Assert.Equal(GateScanResults.Success, await Scan(order.NewTicketCode!));
        Assert.Equal("Releasing|108000.00", await PayoutOf(order.Id));
    }

    [Fact]
    public async Task Combo_listed_by_a_seller_is_scanned_reported_rejected_and_paid_out()
    {
        await ResetDemoData();

        // The seller lists two wallet tickets as one combo, each verified by OTP.
        var first = await Verify("ATSH-VIP-887");
        var second = await Verify("ATSH-VIP-886");
        var listed = await f.Post("api/v1/resale-listings/bulk", new
        {
            items = new[] { new { verificationId = first, resalePrice = 100_000 }, new { verificationId = second, resalePrice = 150_000 } },
            allOrNothing = true
        });
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body.ToString());

        var order = await GateDemoCombo.Buy(f, await ListingOf("ATSH-VIP-887"), buyAsBundle: true);
        Assert.Equal(EscrowStatus.Locked, order.Status);
        var codes = order.NewTicketCode!.Split(',');
        Assert.Equal(2, codes.Length);
        var scanned = codes.Single(c => c.StartsWith("ATSH-VIP-887"));
        var reported = codes.Single(c => c.StartsWith("ATSH-VIP-886"));

        // One ticket enters, the other is reported: the seller is paid for the first one at once.
        Assert.Equal(GateScanResults.Success, await Scan(scanned));
        var report = await f.Post("api/v1/disputes",
            new { escrowId = order.Id, reason = "Gate rejected this ticket", reasonCode = 0, ticketCodes = new[] { reported } },
            seller: ResaleFixture.OtherSeller);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body.ToString());
        Assert.Equal("Releasing|90000.00", await PayoutOf(order.Id));

        // The moderator rejects the report: the rest of the money goes to the seller too.
        using (var scope = f.Core.Services.CreateScope())
            await new ResolveDisputeCommandHandler(scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
                new Moderator(), scope.ServiceProvider.GetRequiredService<IOrganizerGateway>()).Handle(
                new ResolveDisputeCommand { DisputeId = report.Body.GetProperty("data").GetProperty("disputeId").GetGuid(), Decision = DisputeDecision.Reject, Reason = "Gate log is clean" },
                CancellationToken.None);
        var part = (Guid)(await f.Sql(f.Database.CoreConnection, "SELECT id FROM escrow_transactions WHERE payment_reference=@r", ("r", order.PaymentReference + "-1")))!;
        Assert.Equal("Releasing|135000.00", await PayoutOf(part));

        // Seller revenue shows each ticket of the combo with its own amount.
        var mine = await f.Get("api/v1/resale-listings/my-listings?size=50");
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body.ToString());
        Assert.Contains("\"netSellerPayout\":90000", mine.Body.ToString());
        Assert.Contains("\"netSellerPayout\":135000", mine.Body.ToString());
    }

    [Fact]
    public async Task Demo_tickets_can_be_scanned_on_any_day_while_dated_tickets_are_still_checked()
    {
        await ResetDemoData();

        Assert.Equal(4L, await f.Sql(f.Database.MockConnection,
            "SELECT count(*) FROM mock_tickets WHERE ticket_code = ANY(@c) AND event_start_at IS NULL",
            ("c", new[] { "ATSH-GA-999", "ATSH-VIP-888", "ATSH-VIP-887", "ATSH-VIP-886" })));
        Assert.Equal(GateScanResults.WrongDate, await Scan("ATSH-GA-001"));
    }

    private async Task ResetDemoData()
    {
        // Same mapping as the Core appsettings used in production.
        f.Core.Services.GetRequiredService<OrganizerConnectionOptions>().Mappings["production-vip"] = new CoreTicketMapping
        {
            ExternalEventId = "concert-2026", ExternalTierId = "vip-zone-a",
            EventId = MarketEvent, TierId = Guid.Parse("d1111111-1111-1111-1111-111111111111")
        };
        var endpoint = (string)(await f.Sql(f.Database.CoreConnection, "SELECT grpc_endpoint FROM organizers WHERE id=@o", ("o", Guid.Parse(ResaleFixture.Organizer))))!;
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        // Production passes its own endpoint to the seeder; the fixture listens on a random port.
        await f.Sql(f.Database.CoreConnection, "UPDATE organizers SET grpc_endpoint=@e WHERE id=@o", ("e", endpoint), ("o", Guid.Parse(ResaleFixture.Organizer)));
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_bank_code='VCB', payout_account_number='123456789', payout_account_name='TEST' WHERE id IN (@a, @b)",
            ("a", Guid.Parse(ResaleFixture.Seller)), ("b", Guid.Parse(ResaleFixture.OtherSeller)));
    }

    private async Task<string> Verify(string ticketCode)
    {
        var (verificationId, otp) = await f.Start(ticketCode);
        var confirmed = await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
        Assert.True(confirmed.Status == HttpStatusCode.OK, confirmed.Body.ToString());
        return verificationId;
    }

    private async Task<Guid> ListingOf(string ticketCode) => (Guid)(await f.Sql(f.Database.CoreConnection,
        "SELECT id FROM resale_listings WHERE original_ticket_code=@c AND listing_status='Verified'", ("c", ticketCode)))!;

    private async Task<string?> PayoutOf(Guid escrowId) => (string?)await f.Sql(f.Database.CoreConnection,
        "SELECT e.status || '|' || p.amount FROM escrow_transactions e JOIN payout_transactions p ON p.escrow_id=e.id WHERE e.id=@id", ("id", escrowId));

    private async Task<string> Scan(string code)
    {
        using var scope = f.Mock.Services.CreateScope();
        var service = new GateScanService(scope.ServiceProvider.GetRequiredService<OrganizerDbContext>(), new CoreNotifier(f), NullLogger<GateScanService>.Instance);
        return (await service.ScanAsync(new GateScanRequest { ScanId = ResaleFixture.Id(), TicketCode = code, GateName = "Gate A" }, CancellationToken.None)).Result;
    }

    private sealed class CoreNotifier(ResaleFixture f) : ITicketUsedNotifier
    {
        public async Task NotifyAsync(string ticketCode, CancellationToken cancellationToken)
        {
            using var scope = f.Core.Services.CreateScope();
            await new ProcessTicketUsedWebhookCommandHandler(
                scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
                scope.ServiceProvider.GetRequiredService<IEscrowPayoutSettler>())
                .Handle(new ProcessTicketUsedWebhookCommand(new OrganizerTicketUsedWebhookRequest { TicketCode = ticketCode }), cancellationToken);
        }
    }

    private sealed class Moderator : ICurrentUserService
    {
        public Guid? UserId => Guid.Parse("33333333-3333-3333-3333-333333333333");
        public string? Email => "moderator@ticketshield.vn";
        public string? Role => "Moderator";
        public bool IsAuthenticated => true;
    }
}
