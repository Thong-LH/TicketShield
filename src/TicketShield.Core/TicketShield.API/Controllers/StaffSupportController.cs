using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Commands.ReplySupportRequest;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Application.Features.Support.Staff.Commands.ConvertSupportToDispute;
using TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;
using TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;
using TicketShield.Application.Features.Support.Staff.Commands.UpdateStaffSupportStatus;
using TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportDetail;
using TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportQueue;
using TicketShield.Domain.Enums;

namespace TicketShield.API.Controllers;

[Authorize(Policy = "Support.StaffAccess")]
[Route("api/v1/staff/support-requests")]
public class StaffSupportController : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQueue(
        [FromQuery] SupportRequestStatus? status,
        [FromQuery] SupportRequestCategory? category,
        [FromQuery] string? search,
        CancellationToken ct)
    {
        var result = await Mediator.Send(new GetStaffSupportQueueQuery
        {
            Status = status,
            Category = category,
            Search = search
        }, ct);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<StaffSupportDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDetail(
        [FromRoute] Guid id,
        [FromQuery] DateTimeOffset? after,
        [FromQuery] Guid? afterId,
        CancellationToken ct)
    {
        var result = await Mediator.Send(new GetStaffSupportDetailQuery(id, after, afterId), ct);
        return Ok(result);
    }

    public sealed record StaffReplyBody(string Content, string? AttachmentUrl = null, bool IsInternal = false);

    [HttpPost("{id:guid}/messages")]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestMessageDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Reply([FromRoute] Guid id, [FromBody] StaffReplyBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new ReplySupportRequestCommand
        {
            RequestId = id,
            Content = body.Content,
            AttachmentUrl = body.AttachmentUrl,
            IsInternal = body.IsInternal,
            AsStaff = true
        }, ct);
        return Ok(result);
    }

    public sealed record StaffStatusBody(string Action, string? Reason = null, SupportResolutionCode? ResolutionCode = null);

    [HttpPatch("{id:guid}/status")]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateStatus([FromRoute] Guid id, [FromBody] StaffStatusBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new UpdateStaffSupportStatusCommand
        {
            RequestId = id,
            Action = body.Action,
            Reason = body.Reason,
            ResolutionCode = body.ResolutionCode
        }, ct);
        return Ok(result);
    }

    public sealed record ResendEmailBody(string? Mode = null, Guid? EmailRecordId = null, Guid? EscrowId = null);

    [HttpPost("{id:guid}/actions/resend-email")]
    [ProducesResponseType(typeof(ApiResponse<ResendSupportEmailResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ResendEmail([FromRoute] Guid id, [FromBody] ResendEmailBody? body, CancellationToken ct)
    {
        var result = await Mediator.Send(
            new ResendSupportEmailCommand(id, body?.Mode ?? string.Empty, body?.EmailRecordId, body?.EscrowId),
            ct);
        return Ok(result);
    }

    public sealed record ForceReleaseBody(string? VerificationId, string Reason);

    [HttpPost("{id:guid}/actions/release-verification")]
    [ProducesResponseType(typeof(ApiResponse<string>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ForceReleaseVerification([FromRoute] Guid id, [FromBody] ForceReleaseBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new ForceReleaseSupportVerificationCommand(id, body.VerificationId, body.Reason), ct);
        return Ok(result);
    }

    public sealed record ConvertToDisputeBody(string Reason);

    [Authorize(Policy = "Support.ConvertToDispute")]
    [HttpPost("{id:guid}/actions/convert-to-dispute")]
    [ProducesResponseType(typeof(ApiResponse<ConvertSupportToDisputeResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ConvertToDispute([FromRoute] Guid id, [FromBody] ConvertToDisputeBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new ConvertSupportToDisputeCommand(id, body.Reason), ct);
        return Ok(result);
    }
}
