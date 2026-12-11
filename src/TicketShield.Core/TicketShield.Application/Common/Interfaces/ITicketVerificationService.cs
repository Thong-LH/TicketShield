using TicketShield.Application.Resale;

namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// Service trừu tượng điều phối quy trình xác thực vé qua gRPC với Nhà tổ chức (Organizer)
/// và quản lý tin bán lại (Resale Listings).
/// </summary>
public interface ITicketVerificationService
{
    /// <summary>
    /// Bắt đầu quy trình xác thực vé: Yêu cầu Nhà tổ chức gửi mã OTP về email của chủ vé gốc.
    /// </summary>
    Task<VerificationResult> Request(string seller, string key, string ticket, CancellationToken ct);

    Task<VerificationResult> Request(string seller, string key, string ticket, CancellationToken ct, string? organizerId)
        => Request(seller, key, ticket, ct);

    /// <summary>
    /// Gửi lại mã OTP xác thực qua email nếu chưa nhận được.
    /// </summary>
    Task<VerificationResult> Resend(string seller, string id, string key, CancellationToken ct);

    /// <summary>
    /// Nhập OTP xác thực và yêu cầu Nhà tổ chức thực hiện Khóa vé (Lock) chống gian lận.
    /// </summary>
    Task<VerificationResult> Confirm(string seller, string id, string key, string otp, CancellationToken ct);

    /// <summary>
    /// Tra cứu trạng thái phiên xác thực vé.
    /// </summary>
    Task<VerificationResult> Get(string seller, string id, CancellationToken ct);

    /// <summary>
    /// Đóng / hủy phiên xác thực vé trước khi đăng bán.
    /// </summary>
    Task<VerificationResult> Close(string seller, string id, string key, CancellationToken ct);

    /// <summary>
    /// Đăng bán vé lên sàn TicketShield sau khi vé đã được xác thực và khóa thành công.
    /// Luôn tạo listing đơn lẻ (không thuộc gói vé nào).
    /// </summary>
    Task<VerificationResult> Publish(string seller, string key, PublishBody body, CancellationToken ct);

    /// <summary>
    /// Đăng bán một vé vào một gói vé (bundle) đã được người bán chọn.
    /// Chỉ được gọi từ luồng bulk publish: mỗi vé của gói phải có phiên OTP riêng đã verify,
    /// nên không thể dùng để đăng bán vé chưa từng được BTC xác thực.
    /// </summary>
    Task<VerificationResult> PublishBundleItem(
        string seller,
        string key,
        PublishBody body,
        Guid bundleId,
        int bundleTotalTickets,
        bool allOrNothing,
        CancellationToken ct);

    /// <summary>
    /// Hủy tin đăng bán vé và yêu cầu Nhà tổ chức mở khóa vé (Release Lock) trả lại cho chủ vé.
    /// </summary>
    Task<VerificationResult> Cancel(string seller, string id, string key, CancellationToken ct);

    /// <summary>
    /// Hủy tin đăng bán vé qua ListingId: tra cứu phiên gRPC và gọi unlock nếu tồn tại.
    /// Dùng cho REST endpoint SCRUM-33 (POST /api/v1/resale-listings/{id}/cancel).
    /// </summary>
    Task CancelByListingId(string seller, Guid listingId, string key, CancellationToken ct);

    /// <summary>
    /// Lấy danh sách vé công khai đang niêm yết trên thị trường.
    /// </summary>
    Task<List<ListingResult>> Marketplace(int page, int size, CancellationToken ct);

    /// <summary>
    /// Tiến trình ngầm phục hồi các giao dịch phân tán đang bị treo (Reconciliation).
    /// </summary>
    Task RecoverPending(CancellationToken ct);

    /// <summary>
    /// Sang tên vé chính chủ từ Seller sang Buyer qua gRPC với 100% Rollback Protection.
    /// Nếu gRPC đứt kết nối hoặc lỗi, tự động rollback toàn bộ DB transaction không để treo tiền.
    /// </summary>
    Task<TicketShield.Contracts.Organizer.V1.TransferOwnershipResponse> TransferOwnership(
        string seller,
        string verificationId,
        string lockId,
        ulong expectedLockGeneration,
        string buyerRef,
        string buyerEmail,
        string buyerName,
        string? buyerPhone,
        CancellationToken ct);

    /// <summary>
    /// Sang tên vé chính chủ qua ListingId: Tra cứu session và thực hiện TransferOwnership sang BTC qua gRPC.
    /// Dùng trong SePay Webhook khi người mua chuyển khoản thành công để cấp vé mới chính chủ.
    /// </summary>
    Task<TicketShield.Contracts.Organizer.V1.TransferOwnershipResponse> TransferOwnershipByListingId(
        Guid listingId,
        Guid buyerId,
        string buyerEmail,
        string buyerName,
        string? buyerPhone,
        CancellationToken ct);

    /// <summary>Lists in-progress verification sessions owned by the current seller for client recovery.</summary>
    Task<IReadOnlyList<TicketShield.Application.Resale.ActiveVerificationSessionDto>> GetActiveSessions(
        string seller,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TicketShield.Application.Resale.ActiveVerificationSessionDto>>(
            Array.Empty<TicketShield.Application.Resale.ActiveVerificationSessionDto>());

    /// <summary>Force-closes a stuck verification session by support staff so organizer locks are released.</summary>
    Task ForceCloseByStaffAsync(
        string verificationId,
        string staffId,
        CancellationToken ct) => Task.CompletedTask;
}
