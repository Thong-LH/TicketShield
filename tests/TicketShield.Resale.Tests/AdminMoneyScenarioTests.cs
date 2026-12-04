using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Analytics.Queries.GetAdminPlatformAnalytics;
using TicketShield.Application.Features.Admin.Transactions.Queries.GetAdminTransactions;
using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessTicketUsedWebhook;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// The admin money figures on real money flows (cash-flow review 2/12, section 4.5). Each scenario runs the
/// purchase, gate scan, report, moderator decision, bank payout report and refund steps on the test
/// Postgres, then asks the Admin Dashboard and Admin Transactions handlers about the orders it created
/// (by their creation time). Both pages must give the worked numbers of the review and the same numbers as
/// the review's own SQL (K4). Every order keeps in = paid out + refunded + rest with rest ≥ 0 (I1), and the
/// whole platform keeps Inflow = Held + Payout + Refunded + Net revenue (I2).
/// Demo pricing: buyer fee 5%, seller fee 10%, no minimum fee.
/// </summary>
public sealed class AdminMoneyScenarioTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid MarketEvent = Guid.Parse("e1111111-1111-1111-1111-111111111111");
    private static readonly Guid[] SeedOrders =
    [
        Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee01"),
        Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee02"),
        Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee03")
    ];

    // The demo data is reset once per database: a second reset would rewrite orders of earlier scenarios.
    private static readonly ConditionalWeakTable<ResaleFixture, Task> DemoData = new();

    [Fact]
    public async Task Seed_orders_count_their_payout_and_leave_only_their_fees()
    {
        await DemoReady();
        var window = await SeedWindow();

        // 126,000 + 105,000 + 157,500 paid in; 108,000 + 90,000 + 135,000 paid out to the seller.
        await AssertMoney(window, inflow: 388_500m, paidOut: 333_000m, refunded: 0m, held: 0m, netRevenue: 55_500m, gmv: 388_500m);
    }

    [Fact]
    public async Task Single_ticket_is_paid_out_when_its_hold_window_ends()
    {
        await DemoReady();
        var from = Now();

        var order = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        Assert.Equal(EscrowStatus.Locked, order.Status);
        await AssertMoney((from, Now()), inflow: 63_000m, paidOut: 0m, refunded: 0m, held: 63_000m, netRevenue: 0m, gmv: 0m);

        // The hold window is over and Core already knows the seller's bank account.
        await f.Sql(f.Database.CoreConnection,
            "UPDATE escrow_transactions SET unlock_at = now() - interval '1 minute' WHERE id=@id", ("id", order.Id));
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_bank_code='MB', payout_account_number=@a, payout_account_name='SELLER' WHERE id=@s",
            ("a", GateDemoCombo.SellerAccount), ("s", Guid.Parse(ResaleFixture.Seller)));
        await SettleDueOrder(order.Id);
        await BankReport(order.Id, succeeded: true);

        Assert.Equal("Released", await StatusOf(order.Id));
        await AssertMoney((from, Now()), inflow: 63_000m, paidOut: 54_000m, refunded: 0m, held: 0m, netRevenue: 9_000m, gmv: 63_000m);
    }

    [Fact]
    public async Task Single_ticket_is_paid_out_early_by_the_gate_scan()
    {
        await DemoReady();
        var from = Now();

        var order = await GateDemoCombo.Buy(f, await ListingOf("ATSH-GA-999"), buyAsBundle: false);
        await Scan(order.NewTicketCode!);
        Assert.Equal("Releasing", await StatusOf(order.Id));
        // Payout sent but not confirmed by the bank: the money is still held.
        await AssertMoney((from, Now()), inflow: 126_000m, paidOut: 0m, refunded: 0m, held: 126_000m, netRevenue: 0m, gmv: 0m);

        await BankReport(order.Id, succeeded: true);

        await AssertMoney((from, Now()), inflow: 126_000m, paidOut: 108_000m, refunded: 0m, held: 0m, netRevenue: 18_000m, gmv: 126_000m);
    }

    [Fact]
    public async Task Combo_split_by_a_report_then_rejected_pays_the_seller_for_both_tickets()
    {
        await DemoReady();
        var from = Now();

        // Gate demo combo: 100,000 + 150,000. The first ticket enters, the second is reported.
        var order = await GateDemoCombo.Buy(f);
        var codes = order.NewTicketCode!.Split(',');
        await Scan(codes[0]);
        var dispute = await Report(order.Id, codes[1]);
        var part = await PartOf(order);
        await BankReport(order.Id, succeeded: true);
        await AssertMoney((from, Now()), inflow: 262_500m, paidOut: 90_000m, refunded: 0m, held: 157_500m, netRevenue: 15_000m, gmv: 105_000m);

        await Resolve(dispute, DisputeDecision.Reject);
        await BankReport(part, succeeded: true);

        Assert.Equal("Released", await StatusOf(part));
        await AssertMoney((from, Now()), inflow: 262_500m, paidOut: 225_000m, refunded: 0m, held: 0m, netRevenue: 37_500m, gmv: 262_500m);
    }

    [Fact]
    public async Task Combo_split_by_a_report_then_approved_refunds_the_reported_ticket()
    {
        await DemoReady();
        var from = Now();

        // The seller lists two wallet tickets as one combo (100,000 + 150,000), each verified by OTP.
        var first = await Verify("ATSH-VIP-887");
        var second = await Verify("ATSH-VIP-886");
        var listed = await f.Post("api/v1/resale-listings/bulk", new
        {
            items = new[] { new { verificationId = first, resalePrice = 100_000 }, new { verificationId = second, resalePrice = 150_000 } },
            allOrNothing = true
        });
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body.ToString());
        var order = await GateDemoCombo.Buy(f, await ListingOf("ATSH-VIP-887"), buyAsBundle: true);
        var codes = order.NewTicketCode!.Split(',');
        await Scan(codes.Single(c => c.StartsWith("ATSH-VIP-887")));
        var dispute = await Report(order.Id, codes.Single(c => c.StartsWith("ATSH-VIP-886")));
        var part = await PartOf(order);
        await BankReport(order.Id, succeeded: true);

        await Resolve(dispute, DisputeDecision.Approve);
        Assert.Equal("RefundQueued", await StatusOf(part));
        // Approved but not sent yet: the buyer's money is still held.
        await AssertMoney((from, Now()), inflow: 262_500m, paidOut: 90_000m, refunded: 0m, held: 157_500m, netRevenue: 15_000m, gmv: 105_000m);

        await SendQueuedRefunds();

        Assert.Equal("Refunded", await StatusOf(part));
        await AssertMoney((from, Now()), inflow: 262_500m, paidOut: 90_000m, refunded: 157_500m, held: 0m, netRevenue: 15_000m, gmv: 105_000m);
    }

    [Fact]
    public async Task Payment_after_the_hold_ran_out_is_refunded_in_full()
    {
        await DemoReady();
        var from = Now();

        var listingId = await ListSingle(60_000m);
        var (reference, amount) = await Hold(listingId);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE escrow_transactions SET unlock_at = now() - interval '1 minute' WHERE payment_reference=@r", ("r", reference));
        await Pay(reference, amount);
        var orderId = (Guid)(await f.Sql(f.Database.CoreConnection,
            "SELECT id FROM escrow_transactions WHERE payment_reference=@r", ("r", reference)))!;
        Assert.Equal("RefundQueued", await StatusOf(orderId));
        await AssertMoney((from, Now()), inflow: 63_000m, paidOut: 0m, refunded: 0m, held: 63_000m, netRevenue: 0m, gmv: 0m);

        await SendQueuedRefunds();

        Assert.Equal("Refunded", await StatusOf(orderId));
        await AssertMoney((from, Now()), inflow: 63_000m, paidOut: 0m, refunded: 63_000m, held: 0m, netRevenue: 0m, gmv: 0m);
    }

    [Fact]
    public async Task Failed_payout_keeps_the_money_held()
    {
        await DemoReady();
        var from = Now();

        var order = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        await Scan(order.NewTicketCode!);
        await BankReport(order.Id, succeeded: false);

        Assert.Equal("Locked", await StatusOf(order.Id));
        Assert.Equal("Failed", await f.Sql(f.Database.CoreConnection,
            "SELECT status FROM payout_transactions WHERE escrow_id=@id", ("id", order.Id)));
        await AssertMoney((from, Now()), inflow: 63_000m, paidOut: 0m, refunded: 0m, held: 63_000m, netRevenue: 0m, gmv: 0m);
    }

    [Fact]
    public async Task Demo_of_flows_4_and_5_adds_up_to_what_the_buyer_paid()
    {
        await DemoReady();
        var from = Now();

        // Three single tickets of 60,000: the buyer pays 63,000 each, the seller's share is 54,000.
        var a = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        var b = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        var c = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);

        // A enters at the gate and is paid out early.
        await Scan(a.NewTicketCode!);
        await BankReport(a.Id, succeeded: true);
        // C is reported, the report is rejected, the seller is paid.
        await Resolve(await Report(c.Id), DisputeDecision.Reject);
        await BankReport(c.Id, succeeded: true);
        // B is reported, the report is approved, the buyer gets everything back.
        await Resolve(await Report(b.Id), DisputeDecision.Approve);
        await SendQueuedRefunds();

        Assert.Equal("Refunded", await StatusOf(b.Id));
        await AssertMoney((from, Now()), inflow: 189_000m, paidOut: 108_000m, refunded: 63_000m, held: 0m, netRevenue: 18_000m, gmv: 126_000m);
    }

    [Theory]
    [InlineData("RECOMMEND_REFUND", "RefundQueued", "RefundBuyer")]
    [InlineData("RECOMMEND_REJECT_FRAUD", "Releasing", "ReleaseSeller")]
    [InlineData(null, "RefundQueued", "RefundBuyer")]
    public async Task Dispute_nobody_decided_in_72_hours_is_decided_by_the_system(
        string? recommendation, string orderStatus, string resolution)
    {
        await DemoReady();
        var order = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        var dispute = await Report(order.Id);
        Assert.Equal(order.Id, (Guid)(await f.Sql(f.Database.CoreConnection,
            "SELECT escrow_id FROM disputes WHERE id=@d", ("d", dispute)))!);
        // D4: the buyer's report window is the hold window.
        Assert.Equal(true, await f.Sql(f.Database.CoreConnection,
            "SELECT dispute_deadline = unlock_at FROM escrow_transactions WHERE id=@id", ("id", order.Id)));
        await GateLogSays(dispute, recommendation);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE disputes SET created_at = now() - interval '73 hours' WHERE id=@d", ("d", dispute));

        Assert.Equal(1, await AutoResolver().RunOnceAsync());

        Assert.Equal(orderStatus, await StatusOf(order.Id));
        Assert.Equal(resolution, await f.Sql(f.Database.CoreConnection,
            "SELECT resolution FROM disputes WHERE id=@d", ("d", dispute)));
        Assert.Equal(true, await f.Sql(f.Database.CoreConnection,
            "SELECT resolved_by_system FROM disputes WHERE id=@d", ("d", dispute)));
        Assert.Equal(DisputeAutoResolution.SystemUserId, await f.Sql(f.Database.CoreConnection,
            "SELECT resolved_by FROM disputes WHERE id=@d", ("d", dispute)));
        Assert.Equal(false, await f.Sql(f.Database.CoreConnection,
            "SELECT is_active FROM shadow_users WHERE id=@u", ("u", DisputeAutoResolution.SystemUserId)));
        if (resolution == "ReleaseSeller")
        {
            // The seller is paid by the normal flow.
            Assert.Equal(54_000m, await f.Sql(f.Database.CoreConnection,
                "SELECT amount FROM payout_transactions WHERE escrow_id=@id", ("id", order.Id)));
        }
        else
        {
            await SendQueuedRefunds();
            Assert.Equal("Refunded", await StatusOf(order.Id));
        }
    }

    [Fact]
    public async Task Dispute_waiting_48_hours_warns_admins_once_and_is_not_decided_yet()
    {
        await DemoReady();
        var order = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        var dispute = await Report(order.Id);
        await GateLogSays(dispute, DisputeRecommendation.RecommendRefund);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE disputes SET created_at = now() - interval '49 hours' WHERE id=@d", ("d", dispute));

        Assert.Equal(0, await AutoResolver().RunOnceAsync());

        Assert.Equal("Open", await f.Sql(f.Database.CoreConnection, "SELECT status FROM disputes WHERE id=@d", ("d", dispute)));
        Assert.Equal("Disputed", await StatusOf(order.Id));
        var escalatedAt = await f.Sql(f.Database.CoreConnection, "SELECT escalated_at FROM disputes WHERE id=@d", ("d", dispute));
        Assert.IsType<DateTime>(escalatedAt);

        // A second cycle does not warn again.
        await AutoResolver().RunOnceAsync();
        Assert.Equal(escalatedAt, await f.Sql(f.Database.CoreConnection, "SELECT escalated_at FROM disputes WHERE id=@d", ("d", dispute)));
    }

    [Fact]
    public async Task Automatic_refund_that_cannot_be_paid_stays_open_for_staff()
    {
        await DemoReady();
        var order = await GateDemoCombo.Buy(f, await ListSingle(60_000m), buyAsBundle: false);
        var dispute = await Report(order.Id);
        await GateLogSays(dispute, DisputeRecommendation.RecommendRefund);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE disputes SET created_at = now() - interval '73 hours' WHERE id=@d", ("d", dispute));
        // The buyer has no bank account anywhere, so the refund cannot be sent.
        var buyer = Guid.Parse(ResaleFixture.OtherSeller);
        var account = (string?)await f.Sql(f.Database.CoreConnection, "SELECT payout_account_number FROM shadow_users WHERE id=@b", ("b", buyer));
        await f.Sql(f.Database.CoreConnection, "UPDATE shadow_users SET payout_account_number='' WHERE id=@b", ("b", buyer));
        await f.Sql(f.Database.IdentityConnection,
            "UPDATE user_bank_accounts SET \"BankAccountNumber\"='' WHERE \"UserId\"=@b", ("b", buyer));
        try
        {
            Assert.Equal(0, await AutoResolver().RunOnceAsync());

            Assert.Equal("Open", await f.Sql(f.Database.CoreConnection, "SELECT status FROM disputes WHERE id=@d", ("d", dispute)));
            Assert.Equal("Disputed", await StatusOf(order.Id));
            Assert.Contains("bank account", (string)(await f.Sql(f.Database.CoreConnection,
                "SELECT auto_resolve_error FROM disputes WHERE id=@d", ("d", dispute)))!);
        }
        finally
        {
            // Not due any more, so later cycles of other scenarios leave it alone.
            await f.Sql(f.Database.CoreConnection, "UPDATE disputes SET created_at = now() WHERE id=@d", ("d", dispute));
            await f.Sql(f.Database.CoreConnection, "UPDATE shadow_users SET payout_account_number=@a WHERE id=@b",
                ("a", account ?? ""), ("b", buyer));
            await f.Sql(f.Database.IdentityConnection,
                "UPDATE user_bank_accounts SET \"BankAccountNumber\"='0071009876543' WHERE \"UserId\"=@b", ("b", buyer));
        }
    }

    [Fact]
    public async Task Cancelled_event_refunds_held_money_and_lists_paid_out_orders()
    {
        await DemoReady();
        var eventId = await EventOfItsOwn();
        var from = Now();

        var unsold = await ListSingle(60_000m, CancelTestEvent);
        var heldListing = await ListSingle(60_000m, CancelTestEvent);
        var (holdReference, _) = await Hold(heldListing);
        var locked = await GateDemoCombo.Buy(f, await ListSingle(60_000m, CancelTestEvent), buyAsBundle: false);
        var disputed = await GateDemoCombo.Buy(f, await ListSingle(60_000m, CancelTestEvent), buyAsBundle: false);
        var dispute = await Report(disputed.Id);
        var paidOut = await GateDemoCombo.Buy(f, await ListSingle(60_000m, CancelTestEvent), buyAsBundle: false);
        await Scan(paidOut.NewTicketCode!);
        await BankReport(paidOut.Id, succeeded: true);
        Assert.All(new[] { locked, disputed, paidOut }, order =>
            Assert.Equal(eventId, f.Sql(f.Database.CoreConnection,
                "SELECT l.event_id FROM escrow_transactions e JOIN resale_listings l ON l.id = e.listing_id WHERE e.id=@id",
                ("id", order.Id)).GetAwaiter().GetResult()));

        try
        {
            // The organizer reports it through the webhook, with the shared secret.
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/webhooks/organizer/event-cancelled")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { eventId = eventId.ToString("D"), reason = "Artist ill" })
            };
            request.Headers.TryAddWithoutValidation("Authorization", f.Headers.GetValue("authorization"));
            using var response = await f.Http.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var answer = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
                .GetProperty("data")[0];
            Assert.Equal(2, answer.GetProperty("refundedOrders").GetArrayLength());
            Assert.Equal(paidOut.Id, Assert.Single(answer.GetProperty("paidOutOrders").EnumerateArray()).GetProperty("orderId").GetGuid());
            Assert.Equal(1, answer.GetProperty("cancelledHolds").GetInt32());

            Assert.Equal("CANCELLED", await f.Sql(f.Database.CoreConnection, "SELECT status FROM events WHERE id=@e", ("e", eventId)));
            Assert.Equal("Cancelled", await f.Sql(f.Database.CoreConnection, "SELECT listing_status FROM resale_listings WHERE id=@l", ("l", unsold)));
            Assert.Equal("Cancelled", await f.Sql(f.Database.CoreConnection,
                "SELECT status FROM escrow_transactions WHERE payment_reference=@r", ("r", holdReference)));
            Assert.Equal("RefundQueued", await StatusOf(locked.Id));
            Assert.Equal("RefundQueued", await StatusOf(disputed.Id));
            Assert.Equal("RefundBuyer", await f.Sql(f.Database.CoreConnection, "SELECT resolution FROM disputes WHERE id=@d", ("d", dispute)));
            Assert.Equal(true, await f.Sql(f.Database.CoreConnection, "SELECT resolved_by_system FROM disputes WHERE id=@d", ("d", dispute)));
            Assert.Equal("Released", await StatusOf(paidOut.Id));

            await SendQueuedRefunds();

            // Both buyers get everything back, service fee included; the paid-out order keeps its payout.
            Assert.Equal("Refunded", await StatusOf(locked.Id));
            Assert.Equal("Refunded", await StatusOf(disputed.Id));
            await AssertMoney((from, Now()), inflow: 189_000m, paidOut: 54_000m, refunded: 126_000m, held: 0m, netRevenue: 9_000m, gmv: 63_000m);

            // Unknown events and wrong secrets change nothing.
            using var unknown = new HttpRequestMessage(HttpMethod.Post, "api/v1/webhooks/organizer/event-cancelled")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { eventId = "no-such-event", reason = "x" })
            };
            unknown.Headers.TryAddWithoutValidation("Authorization", f.Headers.GetValue("authorization"));
            Assert.Equal(HttpStatusCode.NotFound, (await f.Http.SendAsync(unknown)).StatusCode);
            using var forged = new HttpRequestMessage(HttpMethod.Post, "api/v1/webhooks/organizer/event-cancelled")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { eventId = eventId.ToString("D"), reason = "x" })
            };
            forged.Headers.TryAddWithoutValidation("X-Organizer-Secret", "TicketShieldDevelopmentApiKeyForCapstone2026!");
            Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.SendAsync(forged)).StatusCode);
        }
        finally
        {
            await f.Sql(f.Database.CoreConnection, "UPDATE events SET status='UPCOMING' WHERE id=@e", ("e", eventId));
        }
    }

    private const string CancelTestEvent = "concert-cancel";

    /// <summary>A copy of the market event (own id, own organizer event id) so cancelling it leaves the demo alone.</summary>
    private async Task<Guid> EventOfItsOwn()
    {
        var eventId = Guid.NewGuid();
        var tierId = Guid.NewGuid();
        await f.Sql(f.Database.CoreConnection, """
            INSERT INTO events SELECT (jsonb_populate_record(NULL::events, to_jsonb(e) ||
                jsonb_build_object('id', @id, 'external_event_id', @ext, 'name', 'Cancelled concert'))).* FROM events e WHERE e.id=@src;
            INSERT INTO ticket_tiers SELECT (jsonb_populate_record(NULL::ticket_tiers, to_jsonb(t) ||
                jsonb_build_object('id', @tier, 'event_id', @id))).* FROM ticket_tiers t WHERE t.id=@srcTier;
            """, ("id", eventId), ("ext", CancelTestEvent + "-" + eventId.ToString("N")[..6]), ("src", MarketEvent),
            ("tier", tierId), ("srcTier", Guid.Parse(ResaleFixture.Tier)));
        f.Core.Services.GetRequiredService<OrganizerConnectionOptions>().Mappings["cancel-test"] = new CoreTicketMapping
        {
            ExternalEventId = CancelTestEvent, ExternalTierId = "vip", EventId = eventId, TierId = tierId
        };
        return eventId;
    }

    private DisputeAutoResolveWorker AutoResolver() => new(
        f.Core.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<DisputeAutoResolveWorker>.Instance);

    /// <summary>Stops the harvest of the report and stores the given gate-log recommendation instead.</summary>
    private async Task GateLogSays(Guid disputeId, string? recommendation)
    {
        await f.Sql(f.Database.CoreConnection,
            "UPDATE outbox_messages SET processed_at = now() WHERE event_type = 'DisputeHarvestRequested' AND processed_at IS NULL");
        await f.Sql(f.Database.CoreConnection,
            "UPDATE disputes SET recommendation=@r, harvested_at=now() WHERE id=@d",
            ("r", (object?)recommendation ?? DBNull.Value), ("d", disputeId));
    }

    private sealed record Money(decimal Inflow, decimal PaidOut, decimal Refunded, decimal Held, decimal NetRevenue);

    /// <summary>
    /// Checks the figures of both admin pages for the orders created in <paramref name="window"/>, then
    /// the identities on that window and on the whole platform.
    /// </summary>
    private async Task AssertMoney(
        (DateTimeOffset From, DateTimeOffset To) window,
        decimal inflow, decimal paidOut, decimal refunded, decimal held, decimal netRevenue, decimal gmv)
    {
        var expected = new Money(inflow, paidOut, refunded, held, netRevenue);
        var (dashboard, transactions, dashboardGmv) = await Figures(window);
        Assert.Equal(expected, dashboard);
        Assert.Equal(expected, transactions);
        Assert.Equal(gmv, dashboardGmv);
        var (checkedBySql, smallestRest) = await K4(window);
        Assert.Equal(expected, checkedBySql);
        Assert.True(smallestRest >= 0m, $"An order of the scenario has a negative rest: {smallestRest}");

        // The whole platform: both pages agree, add up, and never leave an order with a negative rest.
        var (allDashboard, allTransactions, _) = await Figures(null);
        Assert.Equal(allDashboard, allTransactions);
        Assert.Equal(allDashboard.Inflow, allDashboard.Held + allDashboard.PaidOut + allDashboard.Refunded + allDashboard.NetRevenue);
        var (allBySql, smallestRestOverall) = await K4(null);
        Assert.Equal(allBySql, allDashboard);
        Assert.True(smallestRestOverall >= 0m, $"An order has a negative rest: {smallestRestOverall}");
    }

    private async Task<(Money Dashboard, Money Transactions, decimal DashboardGmv)> Figures((DateTimeOffset From, DateTimeOffset To)? window)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var analytics = await new GetAdminPlatformAnalyticsQueryHandler(db).Handle(
            new GetAdminPlatformAnalyticsQuery { FromDate = window?.From, ToDate = window?.To }, CancellationToken.None);
        var page = await new GetAdminTransactionsQueryHandler(db).Handle(
            new GetAdminTransactionsQuery { FromDate = window?.From, ToDate = window?.To, Size = 100 }, CancellationToken.None);

        var revenue = analytics.Data!.Revenue;
        var summary = page.Data!.Summary;
        // The trend chart is built from the same orders, so its days add up to Net revenue.
        Assert.Equal(revenue.TotalNetRevenue, analytics.Data.DailyRevenue.Sum(day => day.NetRevenue));

        // Each row of the table splits its own money the same way, so the rows add up to the cards.
        var rows = page.Data.Transactions.Items;
        Assert.All(rows, row =>
            Assert.Equal(row.MoneyIn, row.MoneyPaidOut + row.MoneyRefunded + row.MoneyHeld + row.MoneyRevenue));
        if (page.Data.Transactions.TotalCount == rows.Count)
        {
            Assert.Equal(
                new Money(summary.TotalInflowAmount, summary.TotalPayoutCompletedAmount, summary.TotalRefundedAmount,
                    summary.TotalEscrowLockedAmount, summary.TotalNetRevenue),
                new Money(rows.Sum(row => row.MoneyIn), rows.Sum(row => row.MoneyPaidOut), rows.Sum(row => row.MoneyRefunded),
                    rows.Sum(row => row.MoneyHeld), rows.Sum(row => row.MoneyRevenue)));
        }

        return (
            new Money(revenue.TotalInflow, revenue.TotalPayout, revenue.TotalRefundedAmount, revenue.TotalHeldInEscrow, revenue.TotalNetRevenue),
            new Money(summary.TotalInflowAmount, summary.TotalPayoutCompletedAmount, summary.TotalRefundedAmount,
                summary.TotalEscrowLockedAmount, summary.TotalNetRevenue),
            revenue.TotalGmv);
    }

    /// <summary>Query K4 of the cash-flow review, run on the same orders.</summary>
    private async Task<(Money Money, decimal SmallestRest)> K4((DateTimeOffset From, DateTimeOffset To)? window)
    {
        var from = window?.From ?? new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = window?.To ?? new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var row = (string)(await f.Sql(f.Database.CoreConnection,
            """
            WITH don AS (
              SELECT e.status,
                     e.total_buyer_paid AS vao,
                     COALESCE(p.amount, 0) AS chi,
                     CASE WHEN e.status = 'Refunded'
                          THEN COALESCE(d.refund_amount, e.total_buyer_paid) ELSE 0 END AS hoan
              FROM escrow_transactions e
              LEFT JOIN payout_transactions p ON p.escrow_id = e.id AND p.status = 'Success'
              LEFT JOIN disputes d ON d.escrow_id = e.id AND d.resolution = 'RefundBuyer'
              WHERE e.status IN ('Locked','Releasing','Disputed','RefundQueued','TransferNeedsReview','Released','Refunded')
                AND e.created_at >= @from AND e.created_at <= @to
            )
            SELECT concat_ws('|',
                   COALESCE(SUM(vao), 0),
                   COALESCE(SUM(chi), 0),
                   COALESCE(SUM(hoan), 0),
                   COALESCE(SUM(vao - chi - hoan) FILTER (WHERE status NOT IN ('Released','Refunded')), 0),
                   COALESCE(SUM(vao - chi - hoan) FILTER (WHERE status IN ('Released','Refunded')), 0),
                   COALESCE(MIN(vao - chi - hoan), 0))
            FROM don
            """, ("from", from.ToUniversalTime()), ("to", to.ToUniversalTime())))!;
        var n = row.Split('|').Select(value => decimal.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        return (new Money(n[0], n[1], n[2], n[3], n[4]), n[5]);
    }

    private static DateTimeOffset Now() => DateTimeOffset.UtcNow;

    private async Task<(DateTimeOffset From, DateTimeOffset To)> SeedWindow()
    {
        var first = (DateTime)(await f.Sql(f.Database.CoreConnection,
            "SELECT min(created_at) FROM escrow_transactions WHERE id = ANY(@ids)", ("ids", SeedOrders)))!;
        var last = (DateTime)(await f.Sql(f.Database.CoreConnection,
            "SELECT max(created_at) FROM escrow_transactions WHERE id = ANY(@ids)", ("ids", SeedOrders)))!;
        return (new DateTimeOffset(DateTime.SpecifyKind(first, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc)));
    }

    private Task DemoReady() => DemoData.GetValue(f, ResetDemoData);

    private static async Task ResetDemoData(ResaleFixture f)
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
        await GateDemoCombo.LinkBanksInIdentityOnly(f);
    }

    /// <summary>A new wallet ticket of the seller, verified by OTP and listed alone at its face value.</summary>
    private async Task<Guid> ListSingle(decimal price, string? organizerEventId = null)
    {
        var code = await f.Ticket(price: price);
        if (organizerEventId != null)
        {
            f.Mock.Services.GetRequiredService<MockOrganizer.API.Resale.ResaleOptions>().TicketMappings[code] =
                new() { EventId = organizerEventId, TierId = "vip" };
        }
        var verificationId = await Verify(code);
        var published = await f.Post("api/resale-listings", new { verificationId, resalePrice = price, isPrivate = false });
        Assert.True(published.Status == HttpStatusCode.OK, published.Body.ToString());
        return published.Body.GetProperty("data").GetProperty("listingId").GetGuid();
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

    private async Task<(string Reference, decimal Amount)> Hold(Guid listingId)
    {
        var hold = await f.Post($"api/v1/resale-listings/{listingId}/hold",
            new { recipientName = "Buyer", recipientEmail = "buyer@example.invalid", buyAsBundle = false }, seller: ResaleFixture.OtherSeller);
        Assert.True(hold.Status == HttpStatusCode.OK, hold.Body.ToString());
        var data = hold.Body.GetProperty("data");
        return (data.GetProperty("paymentReference").GetString()!, data.GetProperty("totalBuyerPaid").GetDecimal());
    }

    /// <summary>The SePay credit for a payment reference.</summary>
    private async Task Pay(string reference, decimal amount)
    {
        using var scope = f.Core.Services.CreateScope();
        await new ProcessSePayWebhookCommandHandler(
            scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
            ticketVerificationService: scope.ServiceProvider.GetRequiredService<ITicketVerificationService>())
            .Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = reference, TransferType = "in", TransferAmount = amount, ReferenceCode = "FT" + reference
            }), CancellationToken.None);
    }

    /// <summary>The organizer reports that a ticket entered the venue.</summary>
    private async Task Scan(string code)
    {
        using var scope = f.Core.Services.CreateScope();
        await new ProcessTicketUsedWebhookCommandHandler(
            scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
            scope.ServiceProvider.GetRequiredService<IEscrowPayoutSettler>())
            .Handle(new ProcessTicketUsedWebhookCommand(new OrganizerTicketUsedWebhookRequest { TicketCode = code }), CancellationToken.None);
    }

    /// <summary>The buyer reports the order, or only the given tickets of a combo.</summary>
    private async Task<Guid> Report(Guid orderId, params string[] ticketCodes)
    {
        var report = await f.Post("api/v1/disputes",
            new { escrowId = orderId, reason = "Gate rejected this ticket", reasonCode = 0, ticketCodes },
            seller: ResaleFixture.OtherSeller);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body.ToString());
        return report.Body.GetProperty("data").GetProperty("disputeId").GetGuid();
    }

    private async Task Resolve(Guid disputeId, DisputeDecision decision)
    {
        using var scope = f.Core.Services.CreateScope();
        var result = await new ResolveDisputeCommandHandler(
            scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
            new Moderator(),
            scope.ServiceProvider.GetRequiredService<IOrganizerGateway>())
            .Handle(new ResolveDisputeCommand { DisputeId = disputeId, Decision = decision, Reason = "Checked the gate log" },
                CancellationToken.None);
        Assert.True(result.Success, result.Message);
    }

    /// <summary>The bank's answer to the payout of an order, as Settlement reports it.</summary>
    private async Task BankReport(Guid orderId, bool succeeded)
    {
        using var scope = f.Core.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IPayoutReportApplier>()
            .ApplyAsync(orderId, succeeded, succeeded ? "FT" + orderId.ToString("N")[..10].ToUpperInvariant() : null));
    }

    /// <summary>Runs the automatic settlement until the order's payout has started.</summary>
    private async Task SettleDueOrder(Guid orderId)
    {
        var worker = new AutomaticSettlementWorker(
            f.Core.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AutomaticSettlementWorker>.Instance);
        for (var attempt = 0; attempt < 40 && await StatusOf(orderId) != "Releasing"; attempt++)
        {
            // The hosted worker may hold the lock for this cycle; it settles the order then.
            await worker.ProcessAutomaticPayoutsAsync();
            await Task.Delay(100);
        }
        Assert.Equal("Releasing", await StatusOf(orderId));
    }

    private async Task SendQueuedRefunds()
    {
        using var scope = f.Core.Services.CreateScope();
        await ActivatorUtilities.CreateInstance<SimulatedRefundWorker>(scope.ServiceProvider).ProcessQueuedAsync(CancellationToken.None);
    }

    /// <summary>The order split off a combo by a report on some of its tickets.</summary>
    private async Task<Guid> PartOf(EscrowTransaction order) => (Guid)(await f.Sql(f.Database.CoreConnection,
        "SELECT id FROM escrow_transactions WHERE payment_reference=@r", ("r", order.PaymentReference + "-1")))!;

    private async Task<string?> StatusOf(Guid orderId) => (string?)await f.Sql(f.Database.CoreConnection,
        "SELECT status FROM escrow_transactions WHERE id=@id", ("id", orderId));

    private sealed class Moderator : ICurrentUserService
    {
        public Guid? UserId => Guid.Parse("33333333-3333-3333-3333-333333333333");
        public string? Email => "moderator@ticketshield.vn";
        public string? Role => "Moderator";
        public bool IsAuthenticated => true;
    }
}
