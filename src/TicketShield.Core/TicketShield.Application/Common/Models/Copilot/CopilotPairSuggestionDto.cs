namespace TicketShield.Application.Common.Models.Copilot;

public class CopilotPairSuggestionDto
{
    public Guid BundleId { get; set; }
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string TierName { get; set; } = string.Empty;
    public string Venue { get; set; } = string.Empty;
    public DateTimeOffset EventStartAt { get; set; }
    public bool IsBundleAllOrNothing { get; set; }
    public int BundleAvailableCount { get; set; }
    public bool AreSeatsAdjacent { get; set; }
    public string AdjacencyReason { get; set; } = string.Empty;
    public decimal TotalPrice { get; set; }
    public List<CopilotTicketItemDto> Tickets { get; set; } = [];
}
