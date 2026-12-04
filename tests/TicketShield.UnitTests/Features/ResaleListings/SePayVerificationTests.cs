using System.Net;
using System.Text;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Services;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

/// <summary>D15: a webhook's money is used only after SePay's own API confirms the transaction.</summary>
public class SePayVerificationTests
{
    private static SePayWebhookRequest Payment(decimal amount = 550_000m, string bank = "FTVERIFY01") => new()
    {
        Id = 777001, TransferType = "in", TransferAmount = amount, Content = "TS1A2B3C4D", ReferenceCode = bank,
        TransactionDate = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd HH:mm:ss")
    };

    private sealed class FakeVerifier(params SePayVerificationResult[] answers) : ISePayTransactionVerifier
    {
        private int calls;
        public bool Enabled { get; init; } = true;
        public int Calls => calls;
        public Task<SePayVerification> VerifyAsync(long id, string bankReference, decimal amount, CancellationToken ct = default)
            => Task.FromResult(new SePayVerification(answers[Math.Min(calls++, answers.Length - 1)], "test answer"));
    }

    [Fact]
    public async Task Confirmed_transfer_pays_the_order()
    {
        var (db, _, escrow) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var verifier = new FakeVerifier(SePayVerificationResult.Verified);
        var handler = new ProcessSePayWebhookCommandHandler(db, sePayVerifier: verifier);

        var result = await handler.Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);

        Assert.Equal("Locked", result.Data!.EscrowStatus);
        Assert.NotNull((await db.IncomingTransfers.SingleAsync()).VerifiedAt);
        Assert.Equal(1, verifier.Calls);
    }

    [Theory]
    [InlineData(SePayVerificationResult.NotFound)]
    [InlineData(SePayVerificationResult.Mismatch)]
    public async Task Transfer_SePay_does_not_confirm_is_rejected_and_admins_are_told(SePayVerificationResult answer)
    {
        var (db, listing, escrow) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var alerts = new Mock<IAdminAlertService>();
        var handler = new ProcessSePayWebhookCommandHandler(db, adminAlerts: alerts.Object, sePayVerifier: new FakeVerifier(answer));

        var result = await handler.Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);

        Assert.Equal("Rejected", result.Data!.MatchStatus);
        Assert.Equal(0m, result.Data.RefundAmount);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(escrow.Id))!.Status);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listing.Id))!.ListingStatus);
        alerts.Verify(a => a.NotifyAdminsAsync(It.Is<string>(s => s.Contains("rejected")), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        // SePay sending the same forged webhook again does not get it through either.
        var again = await new ProcessSePayWebhookCommandHandler(db, sePayVerifier: new FakeVerifier(SePayVerificationResult.Verified))
            .Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);
        Assert.True(again.Data!.IsIdempotentDuplicate);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(escrow.Id))!.Status);
    }

    [Fact]
    public async Task SePay_unreachable_keeps_the_money_aside_then_the_recheck_pays_the_order()
    {
        var (db, _, escrow) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var verifier = new FakeVerifier(SePayVerificationResult.Unavailable, SePayVerificationResult.Verified);

        var first = await new ProcessSePayWebhookCommandHandler(db, sePayVerifier: verifier)
            .Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);
        Assert.Equal("PendingVerification", first.Data!.MatchStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(escrow.Id))!.Status);
        var row = await db.IncomingTransfers.SingleAsync();
        Assert.NotNull(row.NextVerificationAt);
        Assert.Equal(1, row.VerificationAttempts);

        // The worker's recheck: the same ledger row goes through the webhook path again.
        row.NextVerificationAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<ProcessSePayWebhookCommand>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessSePayWebhookCommand c, CancellationToken ct) =>
                new ProcessSePayWebhookCommandHandler(db, sePayVerifier: verifier).Handle(c, ct));
        Assert.Equal(1, await IncomingTransferWorker.RetryVerificationAsync(db, sender.Object));

        Assert.Equal(EscrowStatus.Locked, (await db.EscrowTransactions.FindAsync(escrow.Id))!.Status);
        db.ChangeTracker.Clear();
        var after = await db.IncomingTransfers.SingleAsync();
        Assert.Equal(IncomingTransferStatus.Matched, after.MatchStatus);
        Assert.NotNull(after.VerifiedAt);
        Assert.Equal(0, await IncomingTransferWorker.RetryVerificationAsync(db, sender.Object));
    }

    [Fact]
    public async Task Recheck_waits_for_its_turn()
    {
        var (db, _, _) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        await new ProcessSePayWebhookCommandHandler(db, sePayVerifier: new FakeVerifier(SePayVerificationResult.Unavailable))
            .Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);
        var sender = new Mock<ISender>();

        Assert.Equal(0, await IncomingTransferWorker.RetryVerificationAsync(db, sender.Object));
        sender.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Check_is_skipped_when_turned_off_or_for_simulated_payments()
    {
        var (db, _, _) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var off = new FakeVerifier(SePayVerificationResult.NotFound) { Enabled = false };
        var result = await new ProcessSePayWebhookCommandHandler(db, sePayVerifier: off)
            .Handle(new ProcessSePayWebhookCommand(Payment()), CancellationToken.None);
        Assert.Equal("Locked", result.Data!.EscrowStatus);
        Assert.Equal(0, off.Calls);

        var (db2, _, _) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var on = new FakeVerifier(SePayVerificationResult.NotFound);
        var simulated = await new ProcessSePayWebhookCommandHandler(db2, sePayVerifier: on)
            .Handle(new ProcessSePayWebhookCommand(Payment(bank: "SIM_1")) { IsSimulated = true }, CancellationToken.None);
        Assert.Equal("Locked", simulated.Data!.EscrowStatus);
        Assert.Equal(0, on.Calls);
    }

    // ---- The HTTP client against a mocked SePay ----

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(answer(request));
        }
    }

    private static (SePayTransactionVerifier Verifier, StubHandler Http) Client(Func<HttpRequestMessage, HttpResponseMessage> answer, string? token = "tok-123", string? verify = null)
    {
        var settings = new Dictionary<string, string?> { ["SePay:ApiToken"] = token, ["SePay:VerifyTransactions"] = verify };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var stub = new StubHandler(answer);
        return (new SePayTransactionVerifier(new HttpClient(stub), config), stub);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Client_asks_SePay_for_the_transaction_with_the_token()
    {
        var (verifier, http) = Client(_ => Json("""{"status":200,"transaction":{"id":"777001","amount_in":"550000.00","reference_number":"FTVERIFY01"}}"""));

        var check = await verifier.VerifyAsync(777001, "FTVERIFY01", 550_000m);

        Assert.Equal(SePayVerificationResult.Verified, check.Result);
        Assert.Equal("https://my.sepay.vn/userapi/transactions/details/777001", http.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer tok-123", http.Last.Headers.Authorization!.ToString());
        Assert.True(verifier.Enabled);
    }

    [Fact]
    public async Task Client_fails_closed_on_not_found_or_a_different_amount()
    {
        Assert.Equal(SePayVerificationResult.NotFound,
            (await Client(_ => Json("""{"status":404,"messages":{"error":"not found"}}""", HttpStatusCode.NotFound)).Verifier.VerifyAsync(1, "FT1", 1m)).Result);
        Assert.Equal(SePayVerificationResult.NotFound,
            (await Client(_ => Json("""{"status":200,"transaction":null}""")).Verifier.VerifyAsync(1, "FT1", 1m)).Result);
        Assert.Equal(SePayVerificationResult.Mismatch,
            (await Client(_ => Json("""{"transaction":{"amount_in":"10000.00","reference_number":"FT1"}}""")).Verifier.VerifyAsync(1, "FT1", 550_000m)).Result);
        Assert.Equal(SePayVerificationResult.Mismatch,
            (await Client(_ => Json("""{"transaction":{"amount_in":"550000.00","reference_number":"OTHER"}}""")).Verifier.VerifyAsync(1, "FT1", 550_000m)).Result);
    }

    [Fact]
    public async Task Client_reports_SePay_errors_as_unavailable()
    {
        Assert.Equal(SePayVerificationResult.Unavailable,
            (await Client(_ => Json("{}", HttpStatusCode.InternalServerError)).Verifier.VerifyAsync(1, "FT1", 1m)).Result);
        Assert.Equal(SePayVerificationResult.Unavailable,
            (await Client(_ => Json("{}", HttpStatusCode.Unauthorized)).Verifier.VerifyAsync(1, "FT1", 1m)).Result);
        Assert.Equal(SePayVerificationResult.Unavailable,
            (await Client(_ => throw new HttpRequestException("down")).Verifier.VerifyAsync(1, "FT1", 1m)).Result);
    }

    [Fact]
    public async Task Without_a_transaction_id_the_client_searches_by_bank_reference_and_amount()
    {
        var (verifier, http) = Client(_ => Json("""{"transactions":[{"amount_in":"550000.00","reference_number":"FT9"}]}"""));

        Assert.Equal(SePayVerificationResult.Verified, (await verifier.VerifyAsync(0, "FT9", 550_000m)).Result);
        Assert.Equal("https://my.sepay.vn/userapi/transactions/list?reference_number=FT9&amount_in=550000", http.Last!.RequestUri!.ToString());
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", null, false)]
    [InlineData("tok", null, true)]
    [InlineData("tok", "false", false)]
    [InlineData(null, "true", true)]
    public void Check_is_on_by_default_only_when_a_token_is_set(string? token, string? verify, bool enabled)
        => Assert.Equal(enabled, Client(_ => Json("{}"), token, verify).Verifier.Enabled);

    [Fact]
    public async Task Turned_on_without_a_token_the_money_waits()
        => Assert.Equal(SePayVerificationResult.Unavailable,
            (await Client(_ => Json("{}"), token: null, verify: "true").Verifier.VerifyAsync(1, "FT1", 1m)).Result);
}
