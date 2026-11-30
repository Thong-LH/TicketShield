using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockOrganizer.API.Data;
using MockOrganizer.API.Resale;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Entities;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>Seeds and buys the gate demo combo (ATSH-GA-003/004) the way production does.</summary>
internal static class GateDemoCombo
{
    public static readonly Guid Bundle = Guid.Parse("bb222222-2222-2222-2222-222222222222");

    public static async Task StartLikeProduction(ResaleFixture f, bool keepExistingData)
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
                scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(), keepExistingData: keepExistingData,
                organizerApiBaseUrl: f.MockHttp.BaseAddress!.ToString(),
                organizerGrpcEndpoint: scope.ServiceProvider.GetRequiredService<OrganizerConnectionOptions>().Address);
    }

    public static async Task<EscrowTransaction> Buy(ResaleFixture f)
    {
        var listingId = (Guid?)await f.Sql(f.Database.CoreConnection,
            "SELECT id FROM resale_listings WHERE bundle_id=@b AND listing_status='Verified' ORDER BY id LIMIT 1", ("b", Bundle));
        Assert.NotNull(listingId);
        return await Buy(f, listingId.Value, buyAsBundle: true);
    }

    /// <summary>Holds a listing as the buyer and delivers the SePay credit.</summary>
    public static async Task<EscrowTransaction> Buy(ResaleFixture f, Guid listingId, bool buyAsBundle)
    {
        var hold = await f.Post($"api/v1/resale-listings/{listingId}/hold",
            new { recipientName = "Buyer", recipientEmail = "buyer@example.invalid", buyAsBundle }, seller: ResaleFixture.OtherSeller);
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

    // The VPS image deletes appsettings.Development.json, so only this file counts there.
    private static Dictionary<string, TicketMapping> ProductionMappings([CallerFilePath] string here = "") =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../src/MockOrganizer/MockOrganizer.API/appsettings.json")))
            .Build().GetSection("OrganizerResale").Get<ResaleOptions>()!.TicketMappings;
}
