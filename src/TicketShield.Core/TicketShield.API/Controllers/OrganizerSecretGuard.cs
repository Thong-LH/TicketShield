using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Models;

namespace TicketShield.API.Controllers;

/// <summary>
/// Verifies the shared organizer secret on server-to-server organizer endpoints
/// (OrganizerWebhook:Secret, fallback OrganizerGrpc:ApiKey). Fail-closed when unconfigured.
/// </summary>
internal static class OrganizerSecretGuard
{
    public static IActionResult? Check(HttpRequest request, IConfiguration configuration, ILogger logger)
    {
        var secret = configuration["OrganizerWebhook:Secret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = configuration["OrganizerGrpc:ApiKey"];
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("Organizer endpoint rejected: neither OrganizerWebhook:Secret nor OrganizerGrpc:ApiKey is configured.");
            return new ObjectResult(ApiResponse<object>.FailureResponse("Organizer API key is not configured."))
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
        }

        var providedSecret = request.Headers["X-Organizer-Secret"].FirstOrDefault()
            ?? request.Headers["X-Organizer-ApiKey"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(providedSecret))
        {
            var authHeader = request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                var token = authHeader.Trim();
                if (token.StartsWith("Apikey ", StringComparison.OrdinalIgnoreCase))
                    token = token["Apikey ".Length..].Trim();
                else if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    token = token["Bearer ".Length..].Trim();
                providedSecret = token;
            }
        }

        if (string.IsNullOrWhiteSpace(providedSecret) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(providedSecret),
                Encoding.UTF8.GetBytes(secret)))
        {
            logger.LogWarning("Organizer endpoint unauthorized: missing or invalid organizer API key.");
            return new UnauthorizedObjectResult(
                ApiResponse<object>.FailureResponse("Access denied: Invalid Organizer API key."));
        }

        return null;
    }
}
