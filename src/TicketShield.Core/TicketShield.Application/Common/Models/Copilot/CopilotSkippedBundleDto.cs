namespace TicketShield.Application.Common.Models.Copilot;

public class CopilotSkippedBundleDto
{
    public Guid BundleId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string TierName { get; set; } = string.Empty;
    public int BundleTicketCount { get; set; }
    public string Reason { get; set; } = string.Empty;
}
