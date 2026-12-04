using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Events.Commands.CancelEvent;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessTicketUsedWebhook;

namespace TicketShield.API.Controllers;

[Route("api/v1/webhooks/organizer")]
[AllowAnonymous]
public class OrganizerWebhooksController : ApiControllerBase
{
    private readonly ILogger<OrganizerWebhooksController> _logger;
    private readonly IConfiguration _configuration;

    public OrganizerWebhooksController(
        ILogger<OrganizerWebhooksController> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    /// <summary>
    /// SCRUM-170 / BE-CORE-5.2.4c: Receive Organizer webhook when a ticket is used to trigger early payout
    /// </summary>
    [HttpPost("ticket-used")]
    [ProducesResponseType(typeof(ApiResponse<ProcessTicketUsedWebhookResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> HandleTicketUsedWebhook([FromBody] OrganizerTicketUsedWebhookRequest payload)
    {
        var denied = CheckOrganizerSecret();
        if (denied != null)
        {
            return denied;
        }

        var result = await Mediator.Send(new ProcessTicketUsedWebhookCommand(payload));
        return Ok(result);
    }

    public sealed class EventCancelledWebhookRequest
    {
        /// <summary>The organizer's event id (e.g. "concert-2026"), or the TicketShield event id.</summary>
        public string EventId { get; set; } = string.Empty;
        public string? Reason { get; set; }
    }

    /// <summary>
    /// BR-L06: the organizer cancelled an event. Every TicketShield event mapped to it is cancelled
    /// (listings unlisted, holds cancelled, held money refunded 100%).
    /// </summary>
    [HttpPost("event-cancelled")]
    [ProducesResponseType(typeof(ApiResponse<List<CancelEventResponse>>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> HandleEventCancelledWebhook([FromBody] EventCancelledWebhookRequest payload, CancellationToken ct)
    {
        var denied = CheckOrganizerSecret();
        if (denied != null)
        {
            return denied;
        }

        var externalId = payload.EventId?.Trim() ?? string.Empty;
        if (externalId.Length == 0)
        {
            return BadRequest(ApiResponse<object>.FailureResponse("eventId is required."));
        }

        var services = HttpContext.RequestServices;
        var eventIds = new HashSet<Guid>();
        if (Guid.TryParse(externalId, out var coreId))
        {
            eventIds.Add(coreId);
        }
        else
        {
            var mappings = services.GetService<OrganizerConnectionOptions>()?.Mappings.Values ?? Enumerable.Empty<CoreTicketMapping>();
            eventIds.UnionWith(mappings.Where(m => string.Equals(m.ExternalEventId, externalId, StringComparison.Ordinal)).Select(m => m.EventId));
            var db = services.GetRequiredService<ITicketShieldDbContext>();
            eventIds.UnionWith(await db.Events.AsNoTracking().Where(e => e.ExternalEventId == externalId).Select(e => e.Id).ToListAsync(ct));
        }

        if (eventIds.Count == 0)
        {
            _logger.LogWarning("Organizer cancelled event {EventId}, which TicketShield does not know.", externalId);
            return NotFound(ApiResponse<object>.FailureResponse($"No TicketShield event for organizer event '{externalId}'."));
        }

        var results = new List<CancelEventResponse>();
        foreach (var eventId in eventIds)
        {
            var result = await Mediator.Send(new CancelEventCommand
            {
                EventId = eventId,
                Reason = payload.Reason ?? string.Empty,
                Source = "organizer"
            }, ct);
            results.Add(result.Data!);
        }

        return Ok(ApiResponse<List<CancelEventResponse>>.SuccessResponse(results, "Event cancellation applied."));
    }

    /// <summary>
    /// FIX Lỗi 07 / D12: the organizer proves it is the organizer with the shared secret
    /// (OrganizerWebhook:Secret, else OrganizerGrpc:ApiKey). No secret configured means no webhook is
    /// accepted (fail closed): there is no built-in fallback secret any more.
    /// </summary>
    private IActionResult? CheckOrganizerSecret()
    {
        var secret = _configuration["OrganizerWebhook:Secret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = _configuration["OrganizerGrpc:ApiKey"];
        }
        if (string.IsNullOrWhiteSpace(secret))
        {
            _logger.LogError("Organizer webhook rejected: neither OrganizerWebhook:Secret nor OrganizerGrpc:ApiKey is configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<object>.FailureResponse("Organizer webhook is not configured."));
        }

        var providedSecret = Request.Headers["X-Organizer-Secret"].FirstOrDefault()
            ?? Request.Headers["X-Organizer-ApiKey"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(providedSecret))
        {
            var authHeader = Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                var token = authHeader.Trim();
                if (token.StartsWith("Apikey ", StringComparison.OrdinalIgnoreCase)) token = token["Apikey ".Length..].Trim();
                else if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token["Bearer ".Length..].Trim();
                providedSecret = token;
            }
        }

        if (string.IsNullOrWhiteSpace(providedSecret) ||
            !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(providedSecret), System.Text.Encoding.UTF8.GetBytes(secret)))
        {
            _logger.LogWarning("Organizer webhook unauthorized. Missing or invalid secret.");
            return Unauthorized(ApiResponse<object>.FailureResponse("Access denied: Invalid Organizer Webhook secret."));
        }

        return null;
    }
}
