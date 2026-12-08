using System.Globalization;
using System.Text.RegularExpressions;

namespace TicketShield.Infrastructure.Services.Copilot;

internal sealed class CopilotSearchIntent
{
    internal static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex TodayQuestion = new(
        @"\b(?:(?:(?:ngày|ngay)\s+)?(?:hôm nay|hom nay)\s+(?:là\s+|la\s+)?(?:ngày|ngay)\s+(?:mấy|may|nào|nao|bao nhiêu|bao nhieu)|what(?:['’]s| is)\s+(?:the date today|today['’]s date|the date(?=\s*[?!.]?\s*$))|what\s+(?:date|day)\s+is\s+(?:it\s+)?today)\b", MatchOptions);
    private static readonly Regex TicketWords = new(@"\b(?:vé|ve|tickets?|cặp|pairs?|concerts?|sự kiện|su kien|events?|shows?)\b", MatchOptions);
    private static readonly Regex Quantity = new(@"\b(\d+)\s*(?:chiếc\s+|chiec\s+)?(cặp|cap ve|pairs?|vé|ve|tickets?)\b", MatchOptions);
    private static readonly Regex CalendarDate = new(@"\b(\d{4}-\d{2}-\d{2}|\d{1,2}/\d{1,2}(?:/\d{4})?)\b");

    public DateOnly Today { get; }
    public DateOnly? EventDay { get; }
    public DateOnly? EndExclusive { get; }
    public bool InvalidDate { get; }
    public int? RequestedTickets { get; }
    public bool AsksToday { get; }
    public bool DateQuestionOnly { get; }
    public bool NeedsSearch { get; }
    public bool IsVietnamese { get; }
    public bool UseLocalWording { get; }

    public CopilotSearchIntent(string message, DateTimeOffset now)
    {
        Today = DateOnly.FromDateTime(now.ToOffset(VietnamOffset).DateTime);
        IsVietnamese = TicketCopilotService.IsVietnameseInput(message)
            || Regex.IsMatch(message, @"\b(?:hom nay|ngay mai|mai|cuoi tuan|tuan nay|tuan sau|tuan toi|re nhat|mac nhat|dat nhat|tim ve|mua ve)\b", MatchOptions);
        UseLocalWording = Regex.IsMatch(message, @"\b(?:vé|ve|ngày|ngay|hôm nay|hom nay|today|tomorrow|tickets?)\b", MatchOptions);
        AsksToday = TodayQuestion.IsMatch(message);
        var searchText = WithoutTodayQuestion(message);
        var hasTickets = TicketWords.IsMatch(searchText);
        DateQuestionOnly = AsksToday && Regex.IsMatch(searchText,
            @"^(?:[\s\p{P}]|please\b|cho (?:tôi|mình|toi|minh) (?:biết|biet)\b|(?:nhỉ|nhé|ạ|vậy|vay|thế)\b)*$", MatchOptions);
        var date = CalendarDate.Match(searchText);
        if (date.Success)
        {
            var value = date.Value;
            if (value.Contains('/') && value.Count(c => c == '/') == 1)
                value += $"/{Today.Year:D4}";
            if (DateOnly.TryParseExact(value, ["yyyy-MM-dd", "d/M/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                EventDay = parsed;
            else
                InvalidDate = true;
        }
        else if (Regex.IsMatch(searchText, @"\b(?:ngày kia|ngày mốt|day after tomorrow)\b", MatchOptions))
            EventDay = Today.AddDays(2);
        else if (Regex.IsMatch(searchText, @"\b(?:(?:ngày|ngay|sáng|chiều|tối|vé) mai|tomorrow)\b", MatchOptions))
            EventDay = Today.AddDays(1);
        else if (Regex.IsMatch(searchText, @"\b(?:hôm nay|hom nay|today)\b", MatchOptions))
            EventDay = Today;
        else if (CopilotQuickSearch.GetPeriod(searchText, Today) is { } period &&
                 (period.End.DayNumber - period.Start.DayNumber > 1 || Regex.IsMatch(searchText, @"^\s*(?:còn\s+|con\s+)?mai(?:\s+(?:thì sao|thi sao|ra sao))?[\s?!.]*$", MatchOptions)))
        {
            EventDay = period.Start;
            EndExclusive = period.End;
        }

        var quantity = Quantity.Match(searchText);
        if (quantity.Success && int.TryParse(quantity.Groups[1].Value, out var number) && number > 0)
        {
            var pairs = Regex.IsMatch(quantity.Groups[2].Value, @"^(?:cặp|cap|pair)", MatchOptions);
            RequestedTickets = pairs ? (int)Math.Min(2L * number, int.MaxValue) : number;
        }
        NeedsSearch = hasTickets && (EventDay.HasValue || RequestedTickets.HasValue || AsksToday || InvalidDate);
    }

    public string TodayReply => IsVietnamese ? $"Hôm nay là ngày {Today:dd/MM/yyyy}." : $"Today is {Today:yyyy-MM-dd}.";
    internal static string WithoutTodayQuestion(string message) => TodayQuestion.Replace(message, " ");
    public string InvalidDateReply => IsVietnamese ? "Ngày này không hợp lệ. Bạn muốn tìm vé cho ngày nào?" : "That date is invalid. Which event date should I search for?";

    public bool NeedsResultSummary(int shown, int maximum) =>
        AsksToday || EventDay.HasValue || RequestedTickets > maximum || RequestedTickets > shown;

    public string DescribeResults(int shown, bool hasMore, int maximum, bool pairs = false, DateOnly? eventDay = null,
        DateOnly? endExclusive = null, int? requestedTickets = null)
    {
        eventDay ??= EventDay;
        requestedTickets ??= RequestedTickets;
        var day = eventDay.HasValue
            ? (IsVietnamese ? $" cho ngày {eventDay:dd/MM/yyyy}" : $" for {eventDay:yyyy-MM-dd}")
            : "";
        if ((endExclusive ?? EndExclusive) is { } end && eventDay is { } start && end.DayNumber - start.DayNumber > 1)
            day = IsVietnamese ? $" từ {start:dd/MM/yyyy} đến {end.AddDays(-1):dd/MM/yyyy}" : $" from {start:yyyy-MM-dd} through {end.AddDays(-1):yyyy-MM-dd}";
        var summary = shown == 0
            ? (IsVietnamese ? $"Hiện chưa có vé phù hợp đang bán{day}." : $"There are no matching tickets on sale{day}.")
            : (IsVietnamese ? $"Mình tìm thấy {shown} vé phù hợp{day}." : $"I found {shown} matching ticket{(shown == 1 ? "" : "s")}{day}.");
        if (requestedTickets > maximum && (hasMore || shown == maximum))
        {
            var reason = IsVietnamese ? $"Mỗi câu trả lời hiển thị tối đa {maximum} vé." : $"Each reply displays up to {maximum} tickets.";
            summary = hasMore
                ? (IsVietnamese ? $"Bạn yêu cầu {requestedTickets} vé. Đây là {shown} vé phù hợp{day}. {reason}"
                    : $"You asked for {requestedTickets} tickets. Here are {shown} matches{day}. {reason}")
                : (IsVietnamese ? $"Hiện chỉ có {shown} vé phù hợp{day}. {reason}" : $"Only {shown} tickets match{day}. {reason}");
            if (pairs)
                summary += IsVietnamese ? " Vé cặp được hiển thị theo từng cặp trọn vẹn." : "Pairs are shown together.";
        }
        else if (requestedTickets > shown && !hasMore && shown > 0)
            summary = IsVietnamese ? $"Hiện chỉ có {shown} vé phù hợp{day}." : $"Only {shown} matching ticket{(shown == 1 ? " is" : "s are")} available{day}.";
        return AsksToday ? $"{TodayReply} {summary}" : summary;
    }
}
