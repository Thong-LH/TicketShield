using System.Runtime.CompilerServices;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.Data;
using MockOrganizer.API.Resale;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// BR-E08: a ticket transfer without a clear answer is never refunded on the spot. Core asks the organizer
/// again (every minute, TransferReviewWorker) and decides: confirmed → normal 24h hold; not transferred →
/// full refund; no answer after 30 minutes → full refund and revoke; partial combo → full refund and revoke.
/// Runs on the demo combo ATSH-GA-001 + ATSH-GA-002 against the real MockOrganizer.
/// </summary>
public sealed class TransferReviewTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid FirstListing = Guid.Parse("bb111111-1111-1111-1111-222222222201");
    private static readonly Guid SecondListing = Guid.Parse("bb111111-1111-1111-1111-222222222202");
    private static readonly Guid Bundle = Guid.Parse("bb111111-1111-1111-1111-111111111111");
    private static readonly Guid Seller = Guid.Parse(ResaleFixture.Seller);
    private static readonly Guid Buyer = Guid.Parse(ResaleFixture.OtherSeller);
    private const string FirstLock = "d2000000-0000-0000-0000-000000000002";
    private const string SecondLock = "d2000000-0000-0000-0000-000000000003";

    private ResaleOptions Options => f.Mock.Services.GetRequiredService<ResaleOptions>();

    [Fact]
    public async Task Lost_answer_is_held_for_review_and_completed_when_the_organizer_confirms()
    {
        await ResetDemoCombo();
        // The organizer moves the second ticket but Core never hears back.
        var gateway = LossyGateway.LoseAnswer(SecondLock);

        var paid = await PayCombo(gateway);

        Assert.Equal(EscrowStatus.TransferNeedsReview, paid.Status);
        Assert.NotNull(paid.TransferReviewStartedAt);
        Assert.Null(paid.NewTicketCode);
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-002"));

        Assert.Equal(TransferReviewOutcome.Completed, await Review(paid.Id));

        var escrow = await Escrow(paid.Id);
        Assert.Equal(EscrowStatus.Locked, escrow.Status);
        Assert.True(escrow.InSettlementBuffer);
        Assert.NotNull(escrow.TransferredAt);
        Assert.True(escrow.UnlockAt > DateTimeOffset.UtcNow.AddHours(1)); // the normal settlement buffer
        var codes = escrow.NewTicketCode!.Split(',');
        Assert.Equal(2, codes.Length);
        Assert.StartsWith("ATSH-GA-001-TR-", codes[0]);
        Assert.StartsWith("ATSH-GA-002-TR-", codes[1]);
        Assert.Equal([ListingStatus.Sold, ListingStatus.Sold], await ComboListingStatuses());
        Assert.Equal(2, await BuyerTicketCount(codes));
        Assert.Equal(1L, await IssuedCount("ATSH-GA-002")); // asking again never moves a ticket twice
    }

    [Fact]
    public async Task Organizer_saying_nothing_moved_refunds_in_full_and_fences_the_late_request()
    {
        await ResetDemoCombo();
        // The first request never reaches the organizer.
        var gateway = LossyGateway.LoseRequest(FirstLock);

        var paid = await PayCombo(gateway);
        Assert.Equal(EscrowStatus.TransferNeedsReview, paid.Status);

        Assert.Equal(TransferReviewOutcome.Refunded, await Review(paid.Id));

        var escrow = await Escrow(paid.Id);
        Assert.Equal(EscrowStatus.RefundQueued, escrow.Status);
        Assert.False(escrow.OrganizerRevokePending);
        Assert.Equal([ListingStatus.Verified, ListingStatus.Verified], await ComboListingStatuses());
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-001"));

        // The request that was "lost" arrives late: the organizer must refuse it now.
        var late = await Assert.ThrowsAsync<RpcException>(async () => await f.Grpc.TransferOwnershipAsync(
            TransferRequest(FirstLock, "d1000000-0000-0000-0000-000000000002", TransferOperationIds.ForOrder(FirstListing, Buyer, paid.Id)),
            f.Headers));
        Assert.Equal("OPERATION_FENCED", late.Status.Detail);
        Assert.Equal(0L, await IssuedCount("ATSH-GA-001"));
    }

    [Fact]
    public async Task No_answer_for_30_minutes_refunds_in_full_and_revokes_once_the_organizer_is_back()
    {
        await ResetDemoCombo();
        var gateway = LossyGateway.LoseAnswer(FirstLock);
        var paid = await PayCombo(gateway);
        Assert.Equal(EscrowStatus.TransferNeedsReview, paid.Status);
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-001"));

        // Still inside the window: keep asking, decide nothing.
        Assert.Equal(TransferReviewOutcome.StillWaiting, await Review(paid.Id, organizerOffline: true));
        var waiting = await Escrow(paid.Id);
        Assert.Equal(EscrowStatus.TransferNeedsReview, waiting.Status);
        Assert.NotNull(waiting.TransferReviewDecideAt);
        Assert.Contains("Waiting for the organizer", waiting.TransferReviewNote);

        // 30 minutes pass with the organizer still unreachable.
        await Update(paid.Id, e => e.TransferReviewDecideAt = DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Equal(TransferReviewOutcome.RefundedAfterDeadline, await Review(paid.Id, organizerOffline: true));

        var refunded = await Escrow(paid.Id);
        Assert.Equal(EscrowStatus.RefundQueued, refunded.Status);
        Assert.True(refunded.OrganizerRevokePending);
        Assert.Null(refunded.NewTicketCode);
        // Off the market until the organizer confirms the buyer holds nothing.
        Assert.Equal([ListingStatus.Transacting, ListingStatus.Transacting], await ComboListingStatuses());

        // The organizer is back: the revoke goes through on the next pass.
        Assert.Equal(TransferReviewOutcome.RevokeConfirmed, await Review(paid.Id));

        var done = await Escrow(paid.Id);
        Assert.False(done.OrganizerRevokePending);
        Assert.Equal(EscrowStatus.RefundQueued, done.Status);
        Assert.Equal("REVOKED", await IssuedStatus("ATSH-GA-001"));
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-001"));
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-002"));
        Assert.Equal([ListingStatus.Verified, ListingStatus.Verified], await ComboListingStatuses());

        // Asking again changes nothing.
        Assert.Equal(TransferReviewOutcome.NothingToDo, await Review(paid.Id));
    }

    [Fact]
    public async Task Partial_combo_is_refunded_in_full_and_the_moved_ticket_revoked()
    {
        await ResetDemoCombo();
        Options.TicketMappings["ATSH-GA-001"] = new TicketMapping { EventId = "concert-2026", TierId = "ga-zone" };
        Options.TicketMappings.Remove("ATSH-GA-002"); // the organizer clearly refuses the second ticket

        var paid = await PayCombo(gateway: null);
        Assert.Equal(EscrowStatus.TransferNeedsReview, paid.Status);
        Assert.Equal("TRANSFERRED", await TicketStatusOf("ATSH-GA-001"));

        Assert.Equal(TransferReviewOutcome.Refunded, await Review(paid.Id));

        var escrow = await Escrow(paid.Id);
        Assert.Equal(EscrowStatus.RefundQueued, escrow.Status);
        Assert.False(escrow.OrganizerRevokePending); // revoked in the same pass
        Assert.Contains("Partial transfer", escrow.TransferReviewNote);
        Assert.Equal("REVOKED", await IssuedStatus("ATSH-GA-001"));
        Assert.Equal("LOCKED_FOR_RESALE", await TicketStatusOf("ATSH-GA-001"));
        Assert.Equal([ListingStatus.Verified, ListingStatus.Verified], await ComboListingStatuses());
    }

    [Fact]
    public async Task Refunded_combo_can_be_bought_again_by_the_same_buyer()
    {
        await ResetDemoCombo();
        var paid = await PayCombo(LossyGateway.LoseRequest(FirstLock));
        Assert.Equal(TransferReviewOutcome.Refunded, await Review(paid.Id));

        // The fence belongs to the refunded order only.
        var again = await PayCombo(gateway: null);

        Assert.Equal(EscrowStatus.Locked, again.Status);
        Assert.Equal([ListingStatus.Sold, ListingStatus.Sold], await ComboListingStatuses());
    }

    [Fact]
    public async Task Uncertain_error_holds_the_money_instead_of_refunding()
    {
        await ResetDemoCombo();

        var paid = await PayCombo(LossyGateway.LoseRequest(FirstLock));

        Assert.Equal(EscrowStatus.TransferNeedsReview, paid.Status);
        Assert.Equal([ListingStatus.Transacting, ListingStatus.Transacting], await ComboListingStatuses());
        Assert.Contains("Asking the organizer again", paid.TransferReviewNote);
    }

    private async Task<TransferReviewOutcome> Review(Guid escrowId, bool organizerOffline = false)
    {
        using var scope = f.Core.Services.CreateScope();
        var sp = scope.ServiceProvider;
        if (!organizerOffline)
        {
            return await sp.GetRequiredService<ITransferReviewService>().ReviewAsync(escrowId, CancellationToken.None);
        }

        var service = new TransferReviewService(
            sp.GetRequiredService<ITicketShieldDbContext>(),
            new OfflineReconciler(),
            sp.GetRequiredService<IConfiguration>(),
            NullLogger<TransferReviewService>.Instance);
        return await service.ReviewAsync(escrowId, CancellationToken.None);
    }

    // Same as the SePay webhook in production, with the organizer connection swapped when a test needs it.
    private async Task<EscrowTransaction> PayCombo(LossyGateway? gateway)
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
            var sp = scope.ServiceProvider;
            ITicketVerificationService verification = sp.GetRequiredService<ITicketVerificationService>();
            if (gateway is not null)
            {
                gateway.Inner = sp.GetRequiredService<IOrganizerGateway>();
                verification = ActivatorUtilities.CreateInstance<TicketVerificationService>(sp, (IOrganizerGateway)gateway);
            }
            var handler = new ProcessSePayWebhookCommandHandler(
                sp.GetRequiredService<TicketShieldDbContext>(), ticketVerificationService: verification);
            await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = reference, TransferType = "in", TransferAmount = 262_500m, ReferenceCode = "FT" + reference
            }), CancellationToken.None);
        }
        return await Escrow(escrow.Id);
    }

    private async Task<EscrowTransaction> Escrow(Guid id)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    private async Task Update(Guid id, Action<EscrowTransaction> change)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        change(await db.EscrowTransactions.SingleAsync(e => e.Id == id));
        await db.SaveChangesAsync();
    }

    private async Task<int> BuyerTicketCount(string[] codes)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .Tickets.CountAsync(t => codes.Contains(t.TicketCode) && t.CurrentOwnerId == Buyer);
    }

    private static TransferOwnershipRequest TransferRequest(string lockId, string verificationId, string operationId) => new()
    {
        Operation = new OperationContext { OperationId = operationId, VerificationId = verificationId, RequesterRef = ResaleFixture.Seller },
        LockId = lockId,
        ExpectedLockGeneration = 1,
        NewOwnerRef = Buyer.ToString("D"),
        NewOwnerEmail = "buyer@example.invalid",
        NewOwnerName = "Buyer"
    };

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

    private async Task<ListingStatus[]> ComboListingStatuses()
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>().ResaleListings.AsNoTracking()
            .Where(l => l.Id == FirstListing || l.Id == SecondListing)
            .OrderBy(l => l.OriginalTicketCode).Select(l => l.ListingStatus).ToArrayAsync();
    }

    private async Task<string?> TicketStatusOf(string code) =>
        (string?)await f.Sql(f.Database.MockConnection, "SELECT status FROM mock_tickets WHERE ticket_code=@code", ("code", code));

    private async Task<string?> IssuedStatus(string code) =>
        (string?)await f.Sql(f.Database.MockConnection, "SELECT status FROM mock_tickets WHERE ticket_code LIKE @code", ("code", code + "-TR-%"));

    private async Task<long?> IssuedCount(string code) =>
        (long?)await f.Sql(f.Database.MockConnection, "SELECT count(*) FROM mock_tickets WHERE ticket_code LIKE @code AND status <> 'REVOKED'", ("code", code + "-TR-%"));

    private static ResaleOptions ProductionOptions([CallerFilePath] string here = "") =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../src/MockOrganizer/MockOrganizer.API/appsettings.json")))
            .Build().GetSection("OrganizerResale").Get<ResaleOptions>()!;

    /// <summary>The organizer cannot be reached at all.</summary>
    private sealed class OfflineReconciler : IOrganizerTransferReconciler
    {
        public Task<OrganizerTransferCheck> CheckAsync(Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct) =>
            Task.FromResult(new OrganizerTransferCheck(OrganizerTransferState.Unknown, Error: "Could not reach the organizer (HttpRequestException)."));

        public Task<OrganizerRevokeResult> RevokeAsync(Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct) =>
            Task.FromResult(new OrganizerRevokeResult(OrganizerRevokeState.Unknown, "Could not reach the organizer (HttpRequestException)."));
    }

    /// <summary>
    /// The real organizer connection, except that one ticket's transfer is lost on the way: either the request
    /// never arrives, or the organizer does the transfer and the answer never comes back.
    /// </summary>
    private sealed class LossyGateway : IOrganizerGateway
    {
        private readonly string _lockId;
        private readonly bool _requestArrives;
        public IOrganizerGateway Inner { get; set; } = null!;

        private LossyGateway(string lockId, bool requestArrives) { _lockId = lockId; _requestArrives = requestArrives; }

        public static LossyGateway LoseRequest(string lockId) => new(lockId, requestArrives: false);
        public static LossyGateway LoseAnswer(string lockId) => new(lockId, requestArrives: true);

        public async Task<TransferOwnershipResponse> TransferOwnership(TransferOwnershipRequest request, CancellationToken ct)
        {
            if (request.LockId != _lockId) return await Inner.TransferOwnership(request, ct);
            if (_requestArrives) await Inner.TransferOwnership(request, ct);
            throw new RpcException(new Status(StatusCode.Unavailable, "connection reset"));
        }

        public Task<ChallengeView> Request(RequestTicketOtpRequest request, CancellationToken ct) => Inner.Request(request, ct);
        public Task<ChallengeView> Resend(ResendTicketOtpRequest request, CancellationToken ct) => Inner.Resend(request, ct);
        public Task<VerificationReceipt> Confirm(ConfirmOtpAndLockRequest request, CancellationToken ct) => Inner.Confirm(request, ct);
        public Task<OperationView> Operation(GetOperationRequest request, CancellationToken ct) => Inner.Operation(request, ct);
        public Task<VerificationView> Verification(GetVerificationRequest request, CancellationToken ct) => Inner.Verification(request, ct);
        public Task<ResaleLockView> Lock(GetResaleLockRequest request, CancellationToken ct) => Inner.Lock(request, ct);
        public Task<VerificationView> Close(CloseVerificationRequest request, CancellationToken ct) => Inner.Close(request, ct);
        public Task<ReleaseResaleLockResponse> Release(ReleaseResaleLockRequest request, CancellationToken ct) => Inner.Release(request, ct);
        public Task<InvalidateTicketResponse> InvalidateTicket(InvalidateTicketRequest request, CancellationToken ct) => Inner.InvalidateTicket(request, ct);
        public Task<TransferStatusView> TransferStatus(GetTransferStatusRequest request, CancellationToken ct) => Inner.TransferStatus(request, ct);
        public Task<RevokeTransferResponse> RevokeTransfer(RevokeTransferRequest request, CancellationToken ct) => Inner.RevokeTransfer(request, ct);
    }
}
