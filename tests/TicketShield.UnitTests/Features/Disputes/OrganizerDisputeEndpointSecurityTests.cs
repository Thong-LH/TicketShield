using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.API.Controllers;
using TicketShield.API.Services;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes.OrganizerReview;
using TicketShield.Application.Features.Disputes.Queries.GetDisputeEvidenceFile;

namespace TicketShield.UnitTests.Features.Disputes;

public class OrganizerDisputeEndpointSecurityTests
{
    private const string ValidKey = "test-organizer-shared-secret-2026";

    private static (DisputesController Controller, Mock<ISender> Mediator) CreateController(
        string? configuredKey = ValidKey,
        string? headerName = null,
        string? headerValue = null)
    {
        var configValues = new Dictionary<string, string?>();
        if (configuredKey != null)
        {
            configValues["OrganizerGrpc:ApiKey"] = configuredKey;
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var mediator = new Mock<ISender>();
        var services = new ServiceCollection()
            .AddSingleton(mediator.Object)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        if (!string.IsNullOrEmpty(headerName) && headerValue != null)
        {
            httpContext.Request.Headers[headerName] = headerValue;
        }

        var controller = new DisputesController(
            realtime: null!,
            configuration: config,
            logger: NullLogger<DisputesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        return (controller, mediator);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("X-Organizer-Secret", "wrong-key")]
    [InlineData("X-Organizer-ApiKey", "wrong-key")]
    [InlineData("Authorization", "Bearer eyJhbGciOiJIUzI1NiJ9.user-jwt.sig")]
    public async Task OrganizerEndpoints_WithoutValidOrganizerKey_Return401AndDoNotInvokeMediator(
        string? headerName,
        string? headerValue)
    {
        var (controller, mediator) = CreateController(ValidKey, headerName, headerValue);
        var disputeId = Guid.NewGuid();
        var evidenceId = Guid.NewGuid();

        var queueResult = await controller.GetOrganizerQueue(CancellationToken.None);
        var evidenceResult = await controller.GetOrganizerEvidence(disputeId, evidenceId, CancellationToken.None);
        var responseResult = await controller.SubmitOrganizerResponse(
            disputeId,
            new SubmitOrganizerDisputeResponseCommand { Decision = "RESOLVED", Note = "Spoofed" },
            CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(queueResult);
        Assert.IsType<UnauthorizedObjectResult>(evidenceResult);
        Assert.IsType<UnauthorizedObjectResult>(responseResult);

        mediator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OrganizerEndpoints_WhenSecretNotConfigured_FailClosedWith503()
    {
        var (controller, mediator) = CreateController(configuredKey: null, "X-Organizer-Secret", ValidKey);

        var result = await controller.GetOrganizerQueue(CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, obj.StatusCode);
        mediator.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("X-Organizer-Secret", ValidKey)]
    [InlineData("X-Organizer-ApiKey", ValidKey)]
    [InlineData("Authorization", "Apikey " + ValidKey)]
    public async Task OrganizerEndpoints_WithValidOrganizerKey_PassGuardAndCallMediator(
        string headerName,
        string headerValue)
    {
        var (controller, mediator) = CreateController(ValidKey, headerName, headerValue);
        mediator
            .Setup(m => m.Send(It.IsAny<GetOrganizerDisputesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiResponse<List<OrganizerDisputeItemDto>>.SuccessResponse([]));
        mediator
            .Setup(m => m.Send(It.IsAny<GetOrganizerDisputeEvidenceFileQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DisputeEvidenceFileResult { Content = [1, 2, 3], ContentType = "image/png" });

        var queueResult = await controller.GetOrganizerQueue(CancellationToken.None);
        var evidenceResult = await controller.GetOrganizerEvidence(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(queueResult);
        var file = Assert.IsType<FileContentResult>(evidenceResult);
        Assert.Equal("image/png", file.ContentType);
    }
}
