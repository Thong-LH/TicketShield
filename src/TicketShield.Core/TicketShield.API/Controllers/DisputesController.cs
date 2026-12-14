using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes.Commands.AddDisputeEvidence;
using TicketShield.Application.Features.Disputes.Commands.CreateDispute;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Application.Features.Disputes.OrganizerReview;
using TicketShield.Application.Features.Disputes.Queries.GetDisputeEvidenceFile;
using TicketShield.Application.Features.Disputes.Queries.GetDisputeRecommendation;
using TicketShield.Application.Features.Disputes.Queries.GetMyDisputeProgress;
using TicketShield.Application.Features.Disputes.Queries.GetDisputes;
using TicketShield.API.Services;

namespace TicketShield.API.Controllers;

[Authorize]
[Route("api/v1/disputes")]
public class DisputesController(
    DisputeRealtimeNotifier realtime,
    IConfiguration configuration,
    ILogger<DisputesController> logger) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Roles = "Admin,Cskh,Moderator")]
    [ProducesResponseType(typeof(ApiResponse<DisputesOverviewDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetList([FromQuery] string? status, [FromQuery] string? searchKeyword, CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetDisputesQuery { Status = status, SearchKeyword = searchKeyword }, cancellationToken);
        return Ok(result);
    }

    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<CreateDisputeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateDisputeCommand command, CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(command, cancellationToken);
        if (result.Success && result.Data != null) await realtime.NotifyChangedAsync(result.Data.DisputeId);
        return Ok(result);
    }

    [HttpPost("{id:guid}/evidence")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [ProducesResponseType(typeof(ApiResponse<AddDisputeEvidenceResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddEvidence(Guid id, IFormFile? file, CancellationToken cancellationToken)
    {
        byte[] content = Array.Empty<byte>();
        if (file != null)
        {
            await using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            content = buffer.ToArray();
        }

        var result = await Mediator.Send(new AddDisputeEvidenceCommand
        {
            DisputeId = id,
            Content = content,
            ContentType = file?.ContentType
        }, cancellationToken);
        if (result.Success) await realtime.NotifyChangedAsync(id);
        return Ok(result);
    }

    [HttpPost("{id:guid}/resolution")]
    [Authorize(Roles = "Admin,Cskh,Moderator")]
    [ProducesResponseType(typeof(ApiResponse<ResolveDisputeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Resolve(Guid id, [FromBody] ResolveDisputeCommand command, CancellationToken cancellationToken)
    {
        command.DisputeId = id;
        var result = await Mediator.Send(command, cancellationToken);
        if (result.Success) await realtime.NotifyChangedAsync(id);
        return Ok(result);
    }

    [HttpGet("{id:guid}/recommendation")]
    [Authorize(Roles = "Admin,Cskh,Moderator")]
    [ProducesResponseType(typeof(ApiResponse<DisputeRecommendationResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRecommendation(Guid id, CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetDisputeRecommendationQuery { DisputeId = id }, cancellationToken);
        return Ok(result);
    }

    [HttpGet("my-disputes/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<MyDisputeProgressDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyDisputeProgress(Guid id, CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetMyDisputeProgressQuery { DisputeId = id }, cancellationToken);
        return Ok(result);
    }

    [HttpPost("{id:guid}/forward-organizer")]
    [Authorize(Roles = "Admin,Cskh,Moderator")]
    [ProducesResponseType(typeof(ApiResponse<OrganizerDisputeItemDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ForwardToOrganizer(Guid id, [FromBody] ForwardDisputeToOrganizerCommand? body, CancellationToken cancellationToken)
    {
        var command = body ?? new ForwardDisputeToOrganizerCommand();
        command.DisputeId = id;
        var result = await Mediator.Send(command, cancellationToken);
        if (result.Success) await realtime.NotifyChangedAsync(id);
        return Ok(result);
    }

    [HttpGet("organizer-queue")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ApiResponse<List<OrganizerDisputeItemDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetOrganizerQueue(CancellationToken cancellationToken)
    {
        var denied = OrganizerSecretGuard.Check(Request, configuration, logger);
        if (denied != null) return denied;

        var result = await Mediator.Send(new GetOrganizerDisputesQuery(), cancellationToken);
        return Ok(result);
    }

    [HttpGet("organizer-queue/{id:guid}/evidence/{evidenceId:guid}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrganizerEvidence(Guid id, Guid evidenceId, CancellationToken cancellationToken)
    {
        var denied = OrganizerSecretGuard.Check(Request, configuration, logger);
        if (denied != null) return denied;

        var file = await Mediator.Send(new GetOrganizerDisputeEvidenceFileQuery
        {
            DisputeId = id,
            EvidenceId = evidenceId
        }, cancellationToken);
        return File(file.Content, file.ContentType);
    }

    [HttpPost("{id:guid}/organizer-response")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ApiResponse<OrganizerDisputeItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SubmitOrganizerResponse(Guid id, [FromBody] SubmitOrganizerDisputeResponseCommand command, CancellationToken cancellationToken)
    {
        var denied = OrganizerSecretGuard.Check(Request, configuration, logger);
        if (denied != null) return denied;

        command.DisputeId = id;
        var result = await Mediator.Send(command, cancellationToken);
        if (result.Success) await realtime.NotifyChangedAsync(id);
        return Ok(result);
    }

    [HttpGet("{id:guid}/evidence/{evidenceId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetEvidence(Guid id, Guid evidenceId, CancellationToken cancellationToken)
    {
        var file = await Mediator.Send(new GetDisputeEvidenceFileQuery
        {
            DisputeId = id,
            EvidenceId = evidenceId
        }, cancellationToken);
        return File(file.Content, file.ContentType);
    }
}

