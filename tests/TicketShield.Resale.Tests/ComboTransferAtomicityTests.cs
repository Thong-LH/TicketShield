using System.Runtime.CompilerServices;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockOrganizer.API.Data;
using MockOrganizer.API.Resale;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// Production incident 2026-11-30 (payment TS3ZZFXCHT): the Organizer marked ATSH-GA-001 TRANSFERRED,
/// then failed on its missing ticket mapping and committed anyway. Core saw zero issued tickets and
/// queued a full refund while the buyer already owned one ticket.
/// </summary>
public sealed class ComboTransferAtomicityTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid FirstListing = Guid.Parse("bb111111-1111-1111-1111-222222222201");
    private static readonly Guid SecondListing = Guid.Parse("bb111111-1111-1111-1111-222222222202");
    private static readonly Guid Bundle = Guid.Parse("bb111111-1111-1111-1111-111111111111");
    private static readonly Guid Seller = Guid.Parse(ResaleFixture.Seller);
    private static readonly Guid Buyer = Guid.Parse(ResaleFixture.OtherSeller);

    private ResaleOptions Options => f.Mock.Services.GetRequiredService<ResaleOptions>();

    [Fact]
    public async Task Failed_transfer_keeps_the_ticket_locked_for_the_seller()
    {
        var (code, request) = await LockedTicket();
        Options.TicketMappings.Remove(code);

        var error = await Assert.ThrowsAsync<RpcException>(async () => await f.Grpc.TransferOwnershipAsync(request, f.Headers));

        Assert.Equal("TICKET_MAPPING_NOT_CONFIGURED", error.Status.Detail);
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf(code));
        Assert.Equal(0L, await IssuedCount(code));
    }

    [Fact]
    public async Task Failed_transfer_can_be_retried_with_the_same_operation_once_the_cause_is_fixed()
    {
        var (code, request) = await LockedTicket();
        var mapping = Options.TicketMappings[code];
        Options.TicketMappings.Remove(code);
        await Assert.ThrowsAsync<RpcException>(async () => await f.Grpc.TransferOwnershipAsync(request, f.Headers));

        Options.TicketMappings[code] = mapping;
        var retried = await f.Grpc.TransferOwnershipAsync(request, f.Headers);

        Assert.Equal(TransferOutcome.Transferred, retried.Outcome);
        Assert.Equal("TRANSFERRED", await TicketStatusOf(code));
        Assert.Equal(1L, await IssuedCount(code));
    }

    [Fact]
    public void Production_config_maps_every_demo_ticket_on_sale()
    {
        var mappings = ProductionOptions().TicketMappings;

        Assert.Empty(DemoResaleBindingSeeder.Bindings.Select(b => b.TicketCode).Where(code => !mappings.ContainsKey(code)));
    }

    [Fact]
    public async Task Paid_demo_combo_delivers_both_tickets_under_production_config()
    {
        await ResetDemoCombo();

        var escrow = await PayCombo();

        Assert.Equal(EscrowStatus.Locked, escrow.Status);
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-001"));
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-002"));
        Assert.Equal(1L, await IssuedCount("ATSH-GA-001"));
        Assert.Equal(1L, await IssuedCount("ATSH-GA-002"));
        Assert.Equal([ListingStatus.Sold, ListingStatus.Sold], await ComboListingStatuses());
    }

    [Fact]
    public async Task Combo_failing_on_its_first_ticket_is_refunded_with_nothing_transferred()
    {
        await ResetDemoCombo();
        Options.TicketMappings.Remove("ATSH-GA-001");

        var escrow = await PayCombo();

        Assert.Equal(EscrowStatus.RefundQueued, escrow.Status);
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-001"));
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-002"));
        Assert.Equal(0L, await IssuedCount("ATSH-GA-001"));
    }

    [Fact]
    public async Task Combo_failing_on_its_second_ticket_waits_for_review_and_is_not_refunded()
    {
        await ResetDemoCombo();
        Options.TicketMappings["ATSH-GA-001"] = new TicketMapping { EventId = "concert-2026", TierId = "ga-zone" };
        Options.TicketMappings.Remove("ATSH-GA-002");

        var escrow = await PayCombo();

        Assert.Equal(EscrowStatus.TransferNeedsReview, escrow.Status);
        Assert.Null(escrow.NewTicketCode); // BR-E08: no code reaches the buyer until the review decides
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-001"));
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-002"));
        Assert.Equal(0L, await IssuedCount("ATSH-GA-002"));
        Assert.Equal([ListingStatus.Transacting, ListingStatus.Transacting], await ComboListingStatuses());
    }

    private async Task<(string Code, TransferOwnershipRequest Request)> LockedTicket()
    {
        var code = await f.Ticket();
        var (verificationId, otp) = await f.Start(code);
        await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
        var view = await f.Grpc.GetVerificationAsync(
            new GetVerificationRequest { Verification = new VerificationReference { VerificationId = verificationId, RequesterRef = ResaleFixture.Seller } },
            f.Headers);
        return (code, new TransferOwnershipRequest
        {
            Operation = new OperationContext { OperationId = ResaleFixture.Id(), VerificationId = verificationId, RequesterRef = ResaleFixture.Seller },
            LockId = view.CurrentLock.ResaleLock.LockId,
            ExpectedLockGeneration = view.CurrentLock.ResaleLock.Generation,
            NewOwnerRef = ResaleFixture.Id(),
            NewOwnerEmail = "buyer@example.invalid",
            NewOwnerName = "Buyer"
        });
    }

    // Same startup order as production: organizer seed, durable demo locks, then the Core listings.
    private async Task ResetDemoCombo()
    {
        Options.TicketMappings = ProductionOptions().TicketMappings;
        using (var scope = f.Mock.Services.CreateScope())
        {
            await OrganizerDatabaseSeeder.SeedOrganizerAsync(scope.ServiceProvider.GetRequiredService<OrganizerDbContext>());
            await DemoResaleBindingSeeder.SeedAsync(scope.ServiceProvider.GetRequiredService<ResaleStore>(), Options);
        }
        using (var scope = f.Core.Services.CreateScope())
            await DatabaseSeeder.SeedTicketShieldAsync(scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>());
    }

    // Puts the combo on hold and delivers the SePay credit, without email or realtime side effects.
    private async Task<EscrowTransaction> PayCombo()
    {
        var reference = "TS" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = SecondListing, BundleId = Bundle, BuyerId = Buyer, SellerId = Seller,
            OriginalTicketPrice = 250_000m, BuyerFee = 12_500m, SellerFee = 25_000m,
            TotalBuyerPaid = 262_500m, NetSellerPayout = 225_000m, PaymentReference = reference,
            Status = EscrowStatus.Pending, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(10),
            RecipientName = "Buyer", RecipientEmail = "buyer@example.invalid",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        using (var scope = f.Core.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            db.EscrowTransactions.Add(escrow);
            foreach (var listing in await db.ResaleListings.Where(l => l.BundleId == Bundle).ToListAsync())
            {
                listing.ListingStatus = ListingStatus.Transacting;
                db.EscrowTransactionListings.Add(new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = escrow.Id, ListingId = listing.Id });
            }
            await db.SaveChangesAsync();
        }
        using (var scope = f.Core.Services.CreateScope())
        {
            var handler = new ProcessSePayWebhookCommandHandler(
                scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(),
                ticketVerificationService: scope.ServiceProvider.GetRequiredService<ITicketVerificationService>());
            await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = reference, TransferType = "in", TransferAmount = 262_500m, ReferenceCode = "FT" + reference
            }), CancellationToken.None);
        }
        using (var scope = f.Core.Services.CreateScope())
            return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
                .EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrow.Id);
    }

    private async Task<ListingStatus[]> ComboListingStatuses()
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>().ResaleListings.AsNoTracking()
            .Where(l => l.Id == FirstListing || l.Id == SecondListing)
            .OrderBy(l => l.OriginalTicketCode).Select(l => l.ListingStatus).ToArrayAsync();
    }

    private async Task<string?> TicketStatusOf(string code) =>
        (string?)await f.Sql(f.Database.MockConnection, "SELECT status FROM mock_tickets WHERE ticket_code=@code", ("code", code));

    private async Task<long?> IssuedCount(string code) =>
        (long?)await f.Sql(f.Database.MockConnection, "SELECT count(*) FROM mock_tickets WHERE ticket_code LIKE @code", ("code", code + "-TR-%"));

    // The VPS image deletes appsettings.Development.json, so only this file counts there.
    private static ResaleOptions ProductionOptions([CallerFilePath] string here = "") =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../src/MockOrganizer/MockOrganizer.API/appsettings.json")))
            .Build().GetSection("OrganizerResale").Get<ResaleOptions>()!;
}
