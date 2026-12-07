namespace TicketShield.Application.Features.Admin.Analytics.Models;

/// <summary>
/// Thống kê số lượng vé giao dịch, giá trị thanh toán và doanh thu sàn theo từng sự kiện
/// Đáp ứng yêu cầu SCRUM-333 / SCRUM-338 (BE-11.1.5)
/// </summary>
public class EventTransactionAnalyticsDto
{
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string Venue { get; set; } = string.Empty;
    public DateTimeOffset EventStartAt { get; set; }

    /// <summary>
    /// Tổng số tin đăng bán cho sự kiện này.
    /// </summary>
    public int TotalListings { get; set; }

    /// <summary>
    /// Số vé đã bán trong các đơn có ngày tạo trong khoảng lọc: vé của đơn đã trả tiền mà không bị hoàn
    /// (Locked, Releasing, Disputed, Released). Vé combo đếm từng vé, kể cả vé đã tách sang đơn con.
    /// </summary>
    public int TotalTicketsSold { get; set; }

    /// <summary>
    /// Số lượng vé đang mở bán hợp lệ (Verified).
    /// </summary>
    public int TotalTicketsAvailable { get; set; }

    /// <summary>
    /// GMV của sự kiện: tiền người mua trả của các đơn Released, cùng cách tính với ô GMV.
    /// </summary>
    public decimal TotalTransactionVolume { get; set; }

    /// <summary>
    /// Doanh thu ròng của sự kiện, chia từng đơn như <c>OrderMoney</c>; cộng mọi sự kiện bằng ô Net revenue.
    /// </summary>
    public decimal TotalPlatformRevenue { get; set; }
}

