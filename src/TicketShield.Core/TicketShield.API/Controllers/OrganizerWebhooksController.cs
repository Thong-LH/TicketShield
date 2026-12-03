using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;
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
