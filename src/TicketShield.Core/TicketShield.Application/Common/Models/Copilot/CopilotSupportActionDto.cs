namespace TicketShield.Application.Common.Models.Copilot;

public sealed class CopilotSupportActionDto
{
    public string Category { get; set; } = "Other";
    public string Label { get; set; } = string.Empty;
    public string Url { get; set; } = "/support";
}
