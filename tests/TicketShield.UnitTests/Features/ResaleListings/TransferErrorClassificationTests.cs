using Grpc.Core;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Exceptions;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

/// <summary>BR-E08 / A8: only a clear "no" from the organizer refunds at once; anything else is re-asked.</summary>
public class TransferErrorClassificationTests
{
    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.Unknown)]
    [InlineData(StatusCode.Internal)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.DataLoss)]
    public void Errors_that_may_hide_a_done_transfer_are_uncertain(StatusCode code)
    {
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new RpcException(new Status(code, "x"))));
    }

    [Theory]
    [InlineData(StatusCode.FailedPrecondition)]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.InvalidArgument)]
    [InlineData(StatusCode.Aborted)]
    [InlineData(StatusCode.AlreadyExists)]
    [InlineData(StatusCode.Unauthenticated)]
    public void Clear_rejections_by_the_organizer_are_failures(StatusCode code)
    {
        Assert.False(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new RpcException(new Status(code, "x"))));
    }

    [Fact]
    public void Network_and_timeout_errors_are_uncertain()
    {
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new HttpRequestException("reset")));
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new IOException("broken pipe")));
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new TimeoutException()));
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new TaskCanceledException()));
        Assert.True(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(new System.Net.Sockets.SocketException()));
    }

    [Fact]
    public void Core_refusing_the_organizer_answer_is_a_failure()
    {
        Assert.False(ProcessSePayWebhookCommandHandler.IsUncertainTransferError(
            new BusinessRuleViolationException("Organizer did not confirm transfer session")));
    }
}
