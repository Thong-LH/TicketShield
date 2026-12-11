using System.Globalization;
using System.Text;
using TicketShield.Application.Common.Models.Copilot;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services.Copilot;

/// <summary>
/// Deterministic Quick-Intent for Customer Support handoff in Ticky.
/// Normalizes Vietnamese diacritics and common abbreviations; never promises refunds or confirms order state.
/// </summary>
public static class CopilotSupportIntent
{
    public sealed record MatchResult(
        SupportRequestCategory Category,
        string Reply,
        CopilotSupportActionDto Action,
        bool IsPureSupportIntent);

    public static MatchResult? TryMatch(string? rawInput, bool isVietnamese)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        var norm = Normalize(rawInput);

        // Do not hijack explicit ticket search queries (e.g. "tim ve concert...")
        var looksLikeSearch = ContainsAny(norm, "tim ve", "mua ve", "ve re nhat", "ve mac nhat", "search ticket", "find ticket", "cap ve", "pair ticket");

        SupportRequestCategory? category = null;
        if (ContainsAny(norm, "chuyen khoan", "ck xong", "da ck", "chua thay ve", "chua nhan duoc ve", "sai noi dung", "khong khop ma", "not reflected", "paid but no ticket"))
        {
            category = SupportRequestCategory.PaymentNotReflected;
        }
        else if (ContainsAny(norm, "ket khoa", "ve bi khoa", "bi lock", "khong dang ban duoc", "mo khoa ve", "ticket locked", "unlock ticket"))
        {
            category = SupportRequestCategory.TicketLockedWhileListing;
        }
        else if (ContainsAny(norm, "khong nhan duoc mail", "chua nhan duoc mail", "khong thay email", "chua thay mail", "gui lai mail", "resend email", "no email"))
        {
            category = SupportRequestCategory.EmailNotReceived;
        }
        else if (ContainsAny(norm, "chua nhan duoc tien ban", "tien ban ve", "chua giai ngan", "payout", "rut tien"))
        {
            category = SupportRequestCategory.SellerPayoutInquiry;
        }
        else if (ContainsAny(norm, "hoan tien", "tien hoan", "refund", "chua duoc hoan"))
        {
            category = SupportRequestCategory.BuyerRefundInquiry;
        }
        else if (ContainsAny(norm, "gap nhan vien", "ho tro", "cskh", "cham soc khach hang", "support", "khieu nai", "tro giup", "human agent", "talk to staff"))
        {
            category = SupportRequestCategory.Other;
        }

        if (category is null)
        {
            return null;
        }

        var catName = category.Value.ToString();
        var action = new CopilotSupportActionDto
        {
            Category = catName,
            Label = isVietnamese ? "Gửi yêu cầu hỗ trợ" : "Open Support Request",
            Url = $"/support?category={catName}"
        };

        var reply = BuildGuidance(category.Value, isVietnamese);
        return new MatchResult(category.Value, reply, action, IsPureSupportIntent: !looksLikeSearch);
    }

    private static string BuildGuidance(SupportRequestCategory category, bool vi) => category switch
    {
        SupportRequestCategory.PaymentNotReflected => vi
            ? "Bạn kiểm tra mục Vé của tôi (My Tickets) và đối chiếu lại mã nội dung chuyển khoản TS... trên biên lai. Nếu giao dịch vẫn chưa hiển thị, hãy gửi yêu cầu hỗ trợ kèm ảnh biên lai để nhân viên đối chiếu."
            : "Please check My Tickets and verify the TS... transfer reference on your bank receipt. If the order is still missing, open a support request with your receipt so staff can review it.",
        SupportRequestCategory.TicketLockedWhileListing => vi
            ? "Bạn mở lại trang Đăng bán vé để xem thanh khôi phục phiên đang mở; phiên bỏ dở cũng tự mở khóa sau 30 phút. Nếu cần hỗ trợ kiểm tra sớm, hãy gửi yêu cầu hỗ trợ kèm mã vé."
            : "Please reopen the Sell Ticket page to check the session recovery bar; abandoned sessions also unlock automatically after 30 minutes. Open a support request with your ticket code if you need assistance.",
        SupportRequestCategory.EmailNotReceived => vi
            ? "Bạn kiểm tra thư mục Spam/Quảng cáo và xem trực tiếp mã QR trong mục Vé của tôi (My Tickets). Nếu vẫn cần gửi lại email, hãy tạo yêu cầu hỗ trợ để nhân viên kiểm tra."
            : "Please check your Spam/Promotions folder and view your QR directly in My Tickets. Open a support request if you still need staff to resend the email.",
        SupportRequestCategory.SellerPayoutInquiry => vi
            ? "Bạn kiểm tra tài khoản ngân hàng nhận tiền trong mục Tài khoản thanh toán và trạng thái đơn trong Tin đăng của tôi. Nếu đã qua hạn giải ngân mà chưa nhận được, hãy gửi yêu cầu hỗ trợ để nhân viên tra cứu."
            : "Please verify your payout bank account in Payout Accounts and check the listing status. If the payout window has passed, open a support request for staff to inspect.",
        SupportRequestCategory.BuyerRefundInquiry => vi
            ? "Bạn kiểm tra đã liên kết tài khoản ngân hàng nhận hoàn tiền trong hồ sơ chưa. Để tra cứu tiến độ hoàn tiền cụ thể cho đơn của bạn, hãy gửi yêu cầu hỗ trợ kèm mã đơn."
            : "Please verify your bank account is linked in your profile. To check refund progress for a specific order, open a support request with your order reference.",
        _ => vi
            ? "Mình là Ticky — trợ lý tìm vé và giải đáp nhanh. Với các vấn đề về đơn hàng, giao dịch hoặc cần nhân viên kiểm tra trực tiếp, bạn bấm nút bên dưới để gửi yêu cầu hỗ trợ."
            : "I am Ticky, your ticket search assistant. For order, payment, or account issues that need direct staff review, use the button below to open a support request."
    };

    private static string Normalize(string input)
    {
        var formD = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            sb.Append(c == 'đ' ? 'd' : c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));
}
