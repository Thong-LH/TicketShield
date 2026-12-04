namespace TicketShield.Application.Features.Admin.Analytics.Models;

/// <summary>
/// Platform revenue of one day for the Admin Dashboard trend chart (SCRUM-391 / SCRUM-393).
/// Closed orders (Released and Refunded) grouped by their creation day in Vietnam time (UTC+7),
/// with the same per-order numbers as the money cards, so the days add up to Net revenue.
/// </summary>
public class DailyRevenueDto
{
    /// <summary>
    /// Day in Vietnam time, formatted yyyy-MM-dd.
    /// </summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>
    /// What the platform kept from the closed orders created that day (paid minus payout minus refund).
    /// </summary>
    public decimal NetRevenue { get; set; }

    /// <summary>
    /// Total paid by buyers on the Released orders created that day.
    /// </summary>
    public decimal Gmv { get; set; }
}
