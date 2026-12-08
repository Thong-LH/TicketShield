namespace TicketShield.Application.Common.Models.Copilot;

public class CopilotPairSearchResult
{
    public List<CopilotPairSuggestionDto> Pairs { get; set; } = [];
    public bool HasMorePairs { get; set; }
    public List<CopilotSkippedBundleDto> SkippedLargeAllOrNothingBundles { get; set; } = [];
}
