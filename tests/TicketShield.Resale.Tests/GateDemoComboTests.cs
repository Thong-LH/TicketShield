using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.Data;
using MockOrganizer.API.Gate;
using MockOrganizer.API.Resale;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// The gate demo combo must pass both clocks at any hour: buying needs an event at least two hours away,
/// while the gate only admits tickets dated today or tickets without a date.
/// </summary>
public sealed class GateDemoComboTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid Bundle = Guid.Parse("bb222222-2222-2222-2222-222222222222");
    private static readonly string[] Codes = ["ATSH-GA-003", "ATSH-GA-004"];

    [Fact]
    public async Task Bought_combo_is_admitted_at_the_gate_right_after_payment()
    {
        await StartLikeProduction(keepExistingData: false);

        var escrow = await BuyCombo();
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
        await StartLikeProduction(keepExistingData: false);
        await f.Sql(f.Database.CoreConnection, "DELETE FROM escrow_transactions WHERE bundle_id=@b", ("b", Bundle));
        await f.Sql(f.Database.CoreConnection, "DELETE FROM resale_listings WHERE bundle_id=@b", ("b", Bundle));
        await f.Sql(f.Database.CoreConnection, "DELETE FROM tickets WHERE split_part(ticket_code, '-TR-', 1) = ANY(@c)", ("c", Codes));
        await f.Sql(f.Database.MockConnection, "DELETE FROM mock_tickets WHERE ticket_code = ANY(@c)", ("c", Codes));
        await f.Sql(f.Database.MockConnection, "DELETE FROM organizer_resale_records WHERE \"Json\"->>'TicketCode' = ANY(@c)", ("c", Codes));

        await StartLikeProduction(keepExistingData: true);

        Assert.Equal(2L, await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM resale_listings WHERE bundle_id=@b AND listing_status='Verified'", ("b", Bundle)));
        Assert.Equal(2L, await f.Sql(f.Database.MockConnection,
            "SELECT count(*) FROM mock_tickets WHERE ticket_code = ANY(@c) AND status='LOCKED_FOR_RESALE' AND event_start_at IS NULL", ("c", Codes)));
    }

    [Fact]
    public async Task Keep_startup_does_not_put_a_sold_combo_back_on_sale()
    {
        await StartLikeProduction(keepExistingData: false);
        var escrow = await BuyCombo();
        Assert.Equal(EscrowStatus.Locked, escrow.Status);

        await StartLikeProduction(keepExistingData: true);

        Assert.Equal(2L, await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM resale_listings WHERE bundle_id=@b AND listing_status='Sold'", ("b", Bundle)));
        Assert.Equal(2L, await f.Sql(f.Database.MockConnection,
            "SELECT count(*) FROM mock_tickets WHERE ticket_code = ANY(@c) AND status='TRANSFERRED'", ("c", Codes)));
    }

    private async Task StartLikeProduction(bool keepExistingData)
    {
        var options = f.Mock.Services.GetRequiredService<ResaleOptions>();
        options.TicketMappings = ProductionMappings();
        using (var scope = f.Mock.Services.CreateScope())
        {
            await OrganizerDatabaseSeeder.SeedOrganizerAsync(
                scope.ServiceProvider.GetRequiredService<OrganizerDbContext>(), keepExistingData: keepExistingData);
            await DemoResaleBindingSeeder.SeedAsync(scope.ServiceProvider.GetRequiredService<ResaleStore>(), options);
        }
        if (!keepExistingData)
        {
            // A combo bought by an earlier test would block the hold below.
            await f.Sql(f.Database.CoreConnection, "UPDATE escrow_transactions SET status='Refunded' WHERE bundle_id=@b", ("b", Bundle));
        }
        using (var scope = f.Core.Services.CreateScope())
            await DatabaseSeeder.SeedTicketShieldAsync(
                scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(), keepExistingData: keepExistingData);
    }

    private async Task<EscrowTransaction> BuyCombo()
    {
        var listingId = (Guid?)await f.Sql(f.Database.CoreConnection,
            "SELECT id FROM resale_listings WHERE bundle_id=@b AND listing_status='Verified' ORDER BY id LIMIT 1", ("b", Bundle));
        Assert.NotNull(listingId);

        var hold = await f.Post($"api/v1/resale-listings/{listingId}/hold",
            new { recipientName = "Buyer", recipientEmail = "buyer@example.invalid", buyAsBundle = true }, seller: ResaleFixture.OtherSeller);
        Assert.True(hold.Status == HttpStatusCode.OK, hold.Body.ToString());
        var data = hold.Body.GetProperty("data");
        var reference = data.GetProperty("paymentReference").GetString()!;

        using (var scope = f.Core.Services.CreateScope())
        {
            var handler = new ProcessSePayWebhookCommandHandler(
                scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
                ticketVerificationService: scope.ServiceProvider.GetRequiredService<ITicketVerificationService>());
            await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = reference, TransferType = "in", TransferAmount = data.GetProperty("totalBuyerPaid").GetDecimal(),
                ReferenceCode = "FT" + reference
            }), CancellationToken.None);
        }
        using (var scope = f.Core.Services.CreateScope())
            return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
                .EscrowTransactions.AsNoTracking().SingleAsync(e => e.PaymentReference == reference);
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

    // The VPS image deletes appsettings.Development.json, so only this file counts there.
    private static Dictionary<string, TicketMapping> ProductionMappings([CallerFilePath] string here = "") =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../src/MockOrganizer/MockOrganizer.API/appsettings.json")))
            .Build().GetSection("OrganizerResale").Get<ResaleOptions>()!.TicketMappings;
}
