using MediatR;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Commands.SimulatePaymentSuccess;
using TicketShield.Domain.Exceptions;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

/// <summary>D11: the dev "simulate payment" button is the holding buyer's only, and its money is flagged.</summary>
public class SimulatePaymentSuccessTests
{
    private static Mock<ICurrentUserService> User(Guid? id)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(u => u.UserId).Returns(id);
        user.SetupGet(u => u.IsAuthenticated).Returns(id.HasValue);
        return user;
    }

    [Fact]
    public async Task Holding_buyer_can_simulate_and_the_payment_is_flagged_simulated()
    {
        var (db, listing, escrow) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        ProcessSePayWebhookCommand? sent = null;
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<ProcessSePayWebhookCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<ApiResponse<ProcessSePayWebhookResponse>>, CancellationToken>((c, _) => sent = (ProcessSePayWebhookCommand)c)
            .ReturnsAsync(ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(new ProcessSePayWebhookResponse(), "ok"));

        await new SimulatePaymentSuccessCommandHandler(db, mediator.Object, User(escrow.BuyerId).Object)
            .Handle(new SimulatePaymentSuccessCommand(listing.Id), CancellationToken.None);

        Assert.NotNull(sent);
        Assert.True(sent!.IsSimulated);
        Assert.StartsWith("SIM_", sent.Payload.ReferenceCode);
        Assert.Equal(escrow.TotalBuyerPaid, sent.Payload.TransferAmount);
        // Vietnam local time, like SePay.
        var bankTime = ProcessSePayWebhookCommandHandler.BankTime(sent.Payload.TransactionDate)!.Value;
        Assert.True(Math.Abs((bankTime - DateTimeOffset.UtcNow).TotalMinutes) < 2);
    }

    [Fact]
    public async Task Someone_else_cannot_simulate_the_buyers_payment()
    {
        var (db, listing, _) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture();
        var mediator = new Mock<IMediator>();

        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            new SimulatePaymentSuccessCommandHandler(db, mediator.Object, User(Guid.NewGuid()).Object)
                .Handle(new SimulatePaymentSuccessCommand(listing.Id), CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            new SimulatePaymentSuccessCommandHandler(db, mediator.Object, User(null).Object)
                .Handle(new SimulatePaymentSuccessCommand(listing.Id), CancellationToken.None));
        mediator.VerifyNoOtherCalls();
    }
}
