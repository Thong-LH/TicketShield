using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.IncomingTransfers.Commands;
using TicketShield.Application.Features.IncomingTransfers.Queries;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;

namespace TicketShield.API.Controllers.Admin;

/// <summary>BR-E07: the incoming-money ledger for admins (unmatched, duplicate, extra, too little, late).</summary>
[Authorize(Roles = "Admin")]
[Route("api/v1/admin/incoming-transfers")]
public class AdminIncomingTransfersController : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<IncomingTransfersResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] GetIncomingTransfersQuery query, CancellationToken ct)
        => Ok(await Mediator.Send(query, ct));

    public sealed class MatchBody
    {
        public string PaymentReference { get; set; } = string.Empty;
    }

    /// <summary>Match an unmatched transfer to an order (the buyer sent a receipt). Applied like a normal payment.</summary>
    [HttpPost("{id:guid}/match")]
    [ProducesResponseType(typeof(ApiResponse<ProcessSePayWebhookResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Match([FromRoute] Guid id, [FromBody] MatchBody body, CancellationToken ct)
        => Ok(await Mediator.Send(new MatchIncomingTransferCommand { IncomingTransferId = id, PaymentReference = body.PaymentReference }, ct));
}
