namespace TicketShield.Application.Features.Orders.Models;

/// <summary>
/// Thống kê tổng hợp số lượng đơn hàng và dòng tiền của người mua (Buyer)
/// Đáp ứng yêu cầu SCRUM-340 / SCRUM-341 (BE-11.2.1). Tính bằng <see cref="Queries.GetBuyerOrderHistory.BuyerOrderSummaryCalculator"/>.
/// </summary>
public class BuyerOrderSummaryDto
{
    /// <summary>All order entries shown in history, including split combo parts and unpaid orders.</summary>
    public int TotalOrderEntries { get; set; }

    /// <summary>Order entries with a dispute, including open, resolved and rejected cases.</summary>
    public int DisputeOrdersCount { get; set; }

    /// <summary>
    /// Số đơn đã trả tiền. Đơn con tách ra khi khiếu nại một vé trong combo (mã "TSXXXXXXXX-1") được tính chung
    /// với đơn gốc. Giữ chỗ chưa trả (Pending, Expired, Cancelled) không tính.
    /// </summary>
    public int TotalOrders { get; set; }

    /// <summary>
    /// Tổng tiền người mua đã chuyển vào sàn: mọi đơn có tiền vào (Locked, Releasing, Released, Disputed,
    /// RefundQueued, TransferNeedsReview, Refunded). Phần được hoàn ghi riêng ở hai ô dưới.
    /// </summary>
    public decimal TotalSpent { get; set; }

    /// <summary>Đã hoàn xong (Refunded): số hoàn của khiếu nại được duyệt, không có thì cả số đã trả.</summary>
    public decimal TotalRefunded { get; set; }

    /// <summary>Đang chờ hoàn (RefundQueued), tính cùng cách với <see cref="TotalRefunded"/>.</summary>
    public decimal TotalRefundPending { get; set; }

    /// <summary>Số đơn tiền còn nằm trên sàn (Locked, Releasing, Disputed, RefundQueued, TransferNeedsReview), gộp đơn con.</summary>
    public int InEscrowOrdersCount { get; set; }
}
