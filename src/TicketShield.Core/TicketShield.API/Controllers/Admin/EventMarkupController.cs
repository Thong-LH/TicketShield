using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Events.Commands.CancelEvent;
using TicketShield.Application.Features.Admin.EventMarkup.Commands.UpdateEventResaleMarkup;
using TicketShield.Application.Features.Admin.EventMarkup.Models;
using TicketShield.Application.Features.Admin.EventMarkup.Queries.GetAllEventResaleMarkups;
using TicketShield.Application.Features.Admin.EventMarkup.Queries.GetEventResaleMarkup;

namespace TicketShield.API.Controllers.Admin;

[Authorize(Roles = "Admin")]
[Route("api/v1/admin/events")]
public class EventMarkupController : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<List<EventResaleMarkupDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllEvents(CancellationToken ct)
    {
        var result = await Mediator.Send(new GetAllEventResaleMarkupsQuery(), ct);
        return Ok(result);
    }

    public sealed class CancelEventBody
    {
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// BR-L06: record that the organizer cancelled the event. Unlists its resale listings, cancels holds,
    /// refunds 100% of paid orders whose money is still held, and lists the orders already paid out.
    /// </summary>
    [HttpPost("{eventId:guid}/cancel")]
    [ProducesResponseType(typeof(ApiResponse<CancelEventResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> CancelEvent(Guid eventId, [FromBody] CancelEventBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Reason))
        {
            return BadRequest(ApiResponse<object>.FailureResponse("A reason is required."));
        }

        var result = await Mediator.Send(new CancelEventCommand { EventId = eventId, Reason = body.Reason, Source = "admin" }, ct);
        return Ok(result);
    }

    [HttpGet("{eventId:guid}/resale-markup")]
    [ProducesResponseType(typeof(ApiResponse<EventResaleMarkupDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetResaleMarkup(Guid eventId, CancellationToken ct)
    {
        var result = await Mediator.Send(new GetEventResaleMarkupQuery(eventId), ct);
        return Ok(result);
    }

    [HttpPut("{eventId:guid}/resale-markup")]
    [ProducesResponseType(typeof(ApiResponse<EventResaleMarkupDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateResaleMarkup(
        Guid eventId,
        [FromBody] UpdateEventResaleMarkupCommand command,
        CancellationToken ct)
    {
        command.EventId = eventId;
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }
}
