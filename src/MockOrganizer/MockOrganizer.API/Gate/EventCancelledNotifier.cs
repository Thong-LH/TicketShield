namespace MockOrganizer.API.Gate;

/// <summary>BR-L06: tells TicketShield Core that the organizer cancelled an event.</summary>
public interface IEventCancelledNotifier
{
    Task<HttpResponseMessage> NotifyAsync(string eventId, string reason, CancellationToken cancellationToken);
}

/// <summary>Same channel and shared secret as the ticket-used webhook.</summary>
public sealed class HttpEventCancelledNotifier(HttpClient http, IConfiguration configuration) : IEventCancelledNotifier
{
    private const string WebhookPath = "api/v1/webhooks/organizer/event-cancelled";

    public async Task<HttpResponseMessage> NotifyAsync(string eventId, string reason, CancellationToken cancellationToken)
    {
        var secret = configuration["CoreWebhook:Secret"] ?? configuration["OrganizerResale:ApiKey"];
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookPath)
        {
            Content = JsonContent.Create(new { eventId, reason })
        };
        request.Headers.Add("X-Organizer-Secret", secret);
        return await http.SendAsync(request, cancellationToken);
    }
}
