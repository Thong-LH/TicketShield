using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.Data;
using MockOrganizer.API.Gate;
using TicketShield.Domain.Enums;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// The gate demo combo must pass both clocks at any hour: buying needs an event at least two hours away,
/// while the gate only admits tickets dated today or tickets without a date.
/// </summary>
public sealed class GateDemoComboTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid Bundle = GateDemoCombo.Bundle;
    private static readonly string[] Codes = ["ATSH-GA-003", "ATSH-GA-004"];

    [Fact]
    public async Task Bought_combo_is_admitted_at_the_gate_right_after_payment()
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);

        var escrow = await GateDemoCombo.Buy(f);
        Assert.Equal(EscrowStatus.Locked, escrow.Status);
        var issued = escrow.NewTicketCode!.Split(',');
        Assert.Equal(2, issued.Length);

        foreach (var code in issued)
        {
            Assert.Equal(GateScanResults.Success, await Scan(code));
            Assert.Equal(GateScanResults.Duplicate, await Scan(code));
        }
    }

    [Fact]
    public async Task Keep_startup_adds_the_combo_to_a_database_that_does_not_have_it()
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        await f.Sql(f.Database.CoreConnection, "DELETE FROM escrow_transactions WHERE bundle_id=@b", ("b", Bundle));
        await f.Sql(f.Database.CoreConnection, "DELETE FROM resale_listings WHERE bundle_id=@b", ("b", Bundle));
        await f.Sql(f.Database.CoreConnection, "DELETE FROM tickets WHERE split_part(ticket_code, '-TR-', 1) = ANY(@c)", ("c", Codes));
        await f.Sql(f.Database.MockConnection, "DELETE FROM mock_tickets WHERE ticket_code = ANY(@c)", ("c", Codes));
        await f.Sql(f.Database.MockConnection, "DELETE FROM organizer_resale_records WHERE \"Json\"->>'TicketCode' = ANY(@c)", ("c", Codes));

        await GateDemoCombo.StartLikeProduction(f, keepExistingData: true);

        Assert.Equal(2L, await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM resale_listings WHERE bundle_id=@b AND listing_status='Verified'", ("b", Bundle)));
        Assert.Equal(2L, await f.Sql(f.Database.MockConnection,
            "SELECT count(*) FROM mock_tickets WHERE ticket_code = ANY(@c) AND status='LOCKED_FOR_RESALE' AND event_start_at IS NULL", ("c", Codes)));
    }

    [Fact]
    public async Task Keep_startup_does_not_put_a_sold_combo_back_on_sale()
    {
        await GateDemoCombo.StartLikeProduction(f, keepExistingData: false);
        var escrow = await GateDemoCombo.Buy(f);
        Assert.Equal(EscrowStatus.Locked, escrow.Status);

        await GateDemoCombo.StartLikeProduction(f, keepExistingData: true);

        Assert.Equal(2L, await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM resale_listings WHERE bundle_id=@b AND listing_status='Sold'", ("b", Bundle)));
        Assert.Equal(2L, await f.Sql(f.Database.MockConnection,
            "SELECT count(*) FROM mock_tickets WHERE ticket_code = ANY(@c) AND status='TRANSFERRED'", ("c", Codes)));
    }

    private async Task<string> Scan(string code)
    {
        using var scope = f.Mock.Services.CreateScope();
        var service = new GateScanService(scope.ServiceProvider.GetRequiredService<OrganizerDbContext>(),
            new SilentNotifier(), NullLogger<GateScanService>.Instance);
        return (await service.ScanAsync(new GateScanRequest { ScanId = ResaleFixture.Id(), TicketCode = code, GateName = "Gate A" }, CancellationToken.None)).Result;
    }

    private sealed class SilentNotifier : ITicketUsedNotifier
    {
        public Task NotifyAsync(string ticketCode, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
