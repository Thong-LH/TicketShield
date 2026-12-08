using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TicketShield.Application.Common.Models.Copilot;

namespace TicketShield.Infrastructure.Services.Copilot;

// Only handle the request locally when every search constraint is understood.
internal sealed record CopilotQuickSearch(string? Sort, DateOnly? Start, DateOnly? End, int? Quantity, bool FollowUp)
{
    private static readonly Regex Period = new(@"\b(day after tomorrow|ngay kia|ngay mot|ngay mai|tomorrow|mai|hom nay|today|cuoi tuan(?: nay)?|this weekend|weekend|tuan nay|this week|tuan (?:toi|sau)|next week)\b");
    private static readonly Regex Price = new(@"\b(re nhat|thap nhat|cheapest|lowest pric(?:e|ed)|mac nhat|dat nhat|cao nhat|most expensive|highest pric(?:e|ed)|priciest)\b");
    private static readonly Regex TicketCount = new(@"\b(\d+)\s*(?=(?:chiec\s+)?(?:ve|tickets?)\b)");
    private static readonly Regex OtherWords = new(@"\b(cho toi|cho minh|tim giup|cho xem|tim|mua|xem|ve|chiec|gia|su kien|dien ra|vao|trong|co|nao|gi|cac|nhung|danh sach|con|thi sao|ra sao|nhe|vay|please|show me|give me|find|list|what about|how about|are there|are|there|any|the|a|on|for|in|tickets?|events?|shows?|concerts?)\b");

    private static string Fold(string text) => string.Concat(text.ToLowerInvariant().Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).Replace('đ', 'd');

    internal static (DateOnly Start, DateOnly End)? GetPeriod(string text, DateOnly today)
    {
        var match = Period.Match(Fold(text));
        if (!match.Success) return null;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return match.Value switch
        {
            "this week" or "tuan nay" => (monday, monday.AddDays(7)),
            "next week" or "tuan toi" or "tuan sau" => (monday.AddDays(7), monday.AddDays(14)),
            "this weekend" or "weekend" or "cuoi tuan" or "cuoi tuan nay" => (monday.AddDays(5), monday.AddDays(7)),
            "hom nay" or "today" => (today, today.AddDays(1)),
            "day after tomorrow" or "ngay kia" or "ngay mot" => (today.AddDays(2), today.AddDays(3)),
            _ => (today.AddDays(1), today.AddDays(2))
        };
    }

    private static CopilotQuickSearch? Parse(string message, DateOnly today)
    {
        var text = Fold(CopilotSearchIntent.WithoutTodayQuestion(message)).Trim();
        var price = Price.Match(text);
        var period = GetPeriod(text, today);
        if (!price.Success && period == null) return null;
        if (Period.Matches(text).Count > 1 || Price.Matches(text).Count > 1) return null;
        var quantityMatch = TicketCount.Match(text);
        int? quantity = null;
        if (quantityMatch.Success)
        {
            if (!int.TryParse(quantityMatch.Value.Trim(), out var count) || count <= 0) return null;
            quantity = count;
        }
        var rest = OtherWords.Replace(Price.Replace(Period.Replace(TicketCount.Replace(text, " "), " "), " "), " ");
        if (!Regex.IsMatch(rest, @"^[\s?!. ,]*$")) return null;
        var sort = !price.Success ? null : price.Value is "re nhat" or "thap nhat" or "cheapest" or "lowest price" or "lowest priced"
            ? "PRICE_ASC" : "PRICE_DESC";
        var followUp = Regex.IsMatch(text, @"\b(con|thi sao|ra sao|what about|how about)\b")
            || !Regex.IsMatch(text, @"\b(ve|tickets?|su kien|events?|shows?|concerts?|dien ra)\b");
        return new(sort, period?.Start, period?.End, quantity, followUp);
    }

    internal static CopilotQuickSearch? Resolve(string message, CopilotChatRequest request, DateOnly today, out bool needsContext)
    {
        var current = Parse(message, today);
        needsContext = current != null && !string.IsNullOrWhiteSpace(request.CurrentEventContext);
        if (current == null || needsContext) return null;
        if (!current.FollowUp) return current;
        foreach (var previous in request.GetEffectiveHistory().TakeLast(6).Where(m => m.Role == "user").Reverse())
        {
            if (string.IsNullOrWhiteSpace(CopilotSearchIntent.WithoutTodayQuestion(previous.Content).Trim(' ', '?', '.', '!'))) continue;
            var prior = Parse(previous.Content, today);
            if (prior == null)
            {
                needsContext = true;
                return null;
            }
            current = current with { Sort = current.Sort ?? prior.Sort, Start = current.Start ?? prior.Start,
                End = current.End ?? prior.End, Quantity = current.Quantity ?? prior.Quantity };
            if (!prior.FollowUp) break;
        }
        return current;
    }
}
