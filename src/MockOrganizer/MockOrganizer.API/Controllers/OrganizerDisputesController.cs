using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace MockOrganizer.API.Controllers;

/// <summary>
/// Server-to-server proxy for the demo Organizer Portal's Disputes tab.
/// Keeps the shared organizer secret on the MockOrganizer server so the browser
/// never holds or exposes the organizer API key while TicketShield Core remains locked.
/// </summary>
[ApiController]
[Route("api/organizer/disputes")]
public class OrganizerDisputesController(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<OrganizerDisputesController> logger) : ControllerBase
{
    public const string CoreClientName = "core-disputes";

    private string? ResolveSecret() =>
        configuration["CoreWebhook:Secret"] ?? configuration["OrganizerResale:ApiKey"];

    [HttpGet]
    public async Task<IActionResult> GetQueue(CancellationToken ct)
    {
        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("Cannot proxy organizer disputes: neither CoreWebhook:Secret nor OrganizerResale:ApiKey is configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { success = false, message = "Organizer API key is not configured." });
        }

        using var client = httpClientFactory.CreateClient(CoreClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/disputes/organizer-queue");
        request.Headers.Add("X-Organizer-Secret", secret);

        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return new ContentResult
        {
            StatusCode = (int)response.StatusCode,
            Content = body,
            ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json"
        };
    }

    [HttpGet("{id:guid}/evidence/{evidenceId:guid}")]
    public async Task<IActionResult> GetEvidence([FromRoute] Guid id, [FromRoute] Guid evidenceId, CancellationToken ct)
    {
        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("Cannot proxy organizer dispute evidence: neither CoreWebhook:Secret nor OrganizerResale:ApiKey is configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { success = false, message = "Organizer API key is not configured." });
        }

        using var client = httpClientFactory.CreateClient(CoreClientName);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/v1/disputes/organizer-queue/{id}/evidence/{evidenceId}");
        request.Headers.Add("X-Organizer-Secret", secret);

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct);
            return new ContentResult
            {
                StatusCode = (int)response.StatusCode,
                Content = errBody,
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json"
            };
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return File(bytes, contentType);
    }

    [HttpPost("{id:guid}/response")]
    public async Task<IActionResult> SubmitResponse(
        [FromRoute] Guid id,
        [FromBody] SubmitOrganizerDisputeProxyRequest payload,
        CancellationToken ct)
    {
        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("Cannot proxy organizer dispute response: neither CoreWebhook:Secret nor OrganizerResale:ApiKey is configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { success = false, message = "Organizer API key is not configured." });
        }

        using var client = httpClientFactory.CreateClient(CoreClientName);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"api/v1/disputes/{id}/organizer-response")
        {
            Content = JsonContent.Create(new
            {
                decision = payload.Decision ?? string.Empty,
                note = payload.Note ?? string.Empty
            })
        };
        request.Headers.Add("X-Organizer-Secret", secret);

        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return new ContentResult
        {
            StatusCode = (int)response.StatusCode,
            Content = body,
            ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json"
        };
    }

    public sealed class SubmitOrganizerDisputeProxyRequest
    {
        public string? Decision { get; set; }
        public string? Note { get; set; }
    }
}
