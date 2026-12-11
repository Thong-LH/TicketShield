using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models.Copilot;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services.Copilot;

public class TicketCopilotService : ITicketCopilotService
{
    private const int MaxTicketsPerReply = 5;

    private readonly ITicketShieldDbContext _dbContext;
    private readonly IPromptSanitizer _sanitizer;
    private readonly AiAssistantOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TicketCopilotService> _logger;
    private readonly IEscrowBufferSettings? _bufferSettings;
    private readonly TimeProvider _clock;

    private static readonly string SystemInstructionText = $$"""
        You are Ticky — the intelligent, concise AI concierge of the TicketShield ticket marketplace.

        Language policy (CRITICAL):
        - Always respond naturally in the exact language used by the user in their latest message (and conversation history), supporting any language seamlessly (Vietnamese, English, Japanese, Korean, French, etc.).
        - For short or ambiguous English/slang greetings like "sup", "yo", "hey", "hi", or "ok", respond in English unless the user has written Vietnamese words.
        - Tool arguments or database fields may contain event/tier names in Vietnamese or English, but your conversational reply MUST match the user's language.

        Communication style:
        Recommend at most {{MaxTicketsPerReply}} individual tickets per reply, counting each pair as two tickets.
        Use the supplied Vietnam date for calendar questions. For dated ticket requests always search by the event's local start date. Never suggest a different date unless asked.
        When search facts are provided, explain the display limit if it truncated the requested quantity. If fewer matches exist, give the matching count. An empty result means no matching tickets are on sale.
        1. Natural, concise, conversational tone (1 to 3 sentences max).
        2. STRICTLY FORBIDDEN to format responses as mechanical property checklists or forms (- Event: ..., - Tier: ..., - Zone: ..., - Price: ...). Interactive cards are rendered below your message.
        3. STRICTLY FORBIDDEN to append repetitive clichés like "Click the ticket card below..." or "Nhấn vào thẻ vé bên dưới...".
        4. STRICTLY FORBIDDEN to include marketing slogans, fake trust badges, or unsolicited escrow lectures.
        5. When answering price cap queries, state clearly whether the proposed price is within or exceeds the allowed cap using the structured numbers returned by CheckPriceCap.
        6. When answering pair-ticket queries using FindPairResaleTickets:
           - Only claim seats are adjacent when `areSeatsAdjacent` is explicitly true (same zone, same row, consecutive seat numbers). Never claim adjacency from zone labels or consecutive numbers alone.
           - State both seat labels and the total price for the 2 tickets.
           - If `skippedLargeAllOrNothingBundles` is non-empty, briefly explain that those bundles require buying the whole larger bundle together and present any eligible alternative pair (or clearly say no eligible pair is available).
        7. Support handoff safety: Never confirm order/payment status or promise refunds/unlocks yourself. For payment, locked ticket, missing email, or payout issues, give brief general guidance and direct the user to open a support request at /support.
        """;

    public static bool IsVietnameseInput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        const string viAccentedChars = "àáảãạăắằẳẵặâấầẩẫậđèéẻẽẹêếềểễệìíỉĩịòóỏõọôốồổỗộơớờởỡợùúủũụưứừửữựỳýỷỹỵÀÁẢÃẠĂẮẰẲẴẶÂẤẦẨẪẬĐÈÉẺẼẸÊẾỀỂỄỆÌÍỈĨỊÒÓỎÕỌÔỐỒỔỖỘƠỚỜỞỠỢÙÚỦŨỤƯỨỪỬỮỰỲÝỶỸỴ";
        if (text.Any(c => viAccentedChars.Contains(c)))
            return true;

        var tokens = text.ToLowerInvariant().Split(new[] { ' ', ',', '.', '?', '!', '\t', '\n', '-', ':', ';' }, StringSplitOptions.RemoveEmptyEntries);
        var viKeywords = new HashSet<string>
        {
            "tim", "mua", "ve", "gia", "khong", "co", "ban", "cho", "toi", "minh",
            "bao", "nhieu", "o", "dau", "nao", "sao", "gi", "duoc", "hay", "re",
            "dat", "nhat", "khan", "dai", "su", "kien", "san"
        };
        int viCount = tokens.Count(t => viKeywords.Contains(t));
        return viCount >= 2;
    }

    public TicketCopilotService(
        ITicketShieldDbContext dbContext,
        IPromptSanitizer sanitizer,
        IOptions<AiAssistantOptions> options,
        HttpClient httpClient,
        ILogger<TicketCopilotService> logger,
        IEscrowBufferSettings? bufferSettings = null,
        TimeProvider? clock = null)
    {
        _bufferSettings = bufferSettings;
        _clock = clock ?? TimeProvider.System;
        _dbContext = dbContext;
        _sanitizer = sanitizer;
        _options = options.Value;
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<CopilotTicketItemDto>> SearchResaleTicketsAsync(
        string? eventName,
        string? tierName,
        decimal? maxPrice,
        string? zone,
        string? sortBy = null,
        int? limit = null,
        CancellationToken ct = default)
    {
        var result = await SearchTicketsAsync(eventName, tierName, maxPrice, zone, sortBy, limit, null, ct);
        return result.Tickets;
    }

    private static IQueryable<ResaleListing> FilterByEventDay(IQueryable<ResaleListing> query, DateOnly? eventDay, DateOnly? endExclusive)
    {
        if (eventDay is not { } day) return query;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), CopilotSearchIntent.VietnamOffset).ToUniversalTime();
        var end = start.AddDays(endExclusive.HasValue ? endExclusive.Value.DayNumber - day.DayNumber : 1);
        return query.Where(l => l.Event.EventStartAt >= start && l.Event.EventStartAt < end);
    }

    private async Task<(List<CopilotTicketItemDto> Tickets, bool HasMore)> SearchTicketsAsync(
        string? eventName, string? tierName, decimal? maxPrice, string? zone, string? sortBy,
        int? limit, DateOnly? eventDay, CancellationToken ct, DateOnly? endExclusive = null)
    {
        var now = _clock.GetUtcNow();
        var marketClosesForEventsBefore = now + await ResaleCutoff.GetAsync(_bufferSettings, ct);
        var query = _dbContext.ResaleListings
            .AsNoTracking()
            .Include(l => l.Event)
            .Include(l => l.Tier)
            .Where(l => l.ListingStatus == ListingStatus.Verified && !l.IsPrivate)
            .Where(l => l.Event.EventStartAt > marketClosesForEventsBefore);

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            var cleanEvent = _sanitizer.SanitizeUserInput(eventName).ToLower();
            query = query.Where(l => l.Event.Name.ToLower().Contains(cleanEvent));
        }

        if (!string.IsNullOrWhiteSpace(tierName))
        {
            var cleanTier = _sanitizer.SanitizeUserInput(tierName).ToLower();
            query = query.Where(l => l.Tier.TierName.ToLower().Contains(cleanTier));
        }

        if (maxPrice.HasValue && maxPrice.Value > 0)
        {
            query = query.Where(l => l.ResalePrice <= maxPrice.Value);
        }

        if (!string.IsNullOrWhiteSpace(zone))
        {
            var cleanZone = _sanitizer.SanitizeUserInput(zone).ToLower();
            query = query.Where(l => l.SeatZone != null && l.SeatZone.ToLower().Contains(cleanZone));
        }

        query = FilterByEventDay(query, eventDay, endExclusive);
        var sortedQuery = sortBy?.ToUpperInvariant() switch
        {
            "PRICE_DESC" => query.OrderByDescending(l => l.ResalePrice),
            "DATE_ASC" => query.OrderBy(l => l.Event.EventStartAt),
            _ => query.OrderBy(l => l.ResalePrice)
        };

        var effectiveLimit = limit is > 0 ? Math.Min(limit.Value, MaxTicketsPerReply) : MaxTicketsPerReply;
        var listings = await sortedQuery
            .Take(effectiveLimit + 1)
            .ToListAsync(ct);

        var tickets = listings.Take(effectiveLimit).Select(l => new CopilotTicketItemDto
        {
            ListingId = l.Id,
            EventId = l.EventId,
            EventName = _sanitizer.SanitizeDatabaseContent(l.Event.Name),
            TierName = _sanitizer.SanitizeDatabaseContent(l.Tier.TierName),
            SeatZone = l.SeatZone,
            ResalePrice = l.ResalePrice,
            OriginalPrice = l.OriginalPrice,
            DiscountPercentage = l.DiscountPercentage,
            EventStartAt = l.Event.EventStartAt,
            Venue = _sanitizer.SanitizeDatabaseContent(l.Event.Venue),
            BundleId = l.BundleId,
            IsBundleAllOrNothing = l.IsBundleAllOrNothing,
            BundleTotalTickets = l.BundleTotalTickets
        }).ToList();
        return (tickets, listings.Count > effectiveLimit);
    }

    public Task<CopilotPairSearchResult> FindPairResaleTicketsAsync(
        string? eventName,
        string? tierName,
        decimal? maxTotalPrice,
        string? zone,
        bool requireAdjacentSeats = false,
        CancellationToken ct = default) =>
        FindPairsAsync(eventName, tierName, maxTotalPrice, zone, requireAdjacentSeats, null, null, ct);

    private async Task<CopilotPairSearchResult> FindPairsAsync(string? eventName, string? tierName,
        decimal? maxTotalPrice, string? zone, bool requireAdjacentSeats, int? requestedTickets, DateOnly? eventDay, CancellationToken ct, DateOnly? endExclusive = null)
    {
        var now = _clock.GetUtcNow();
        var marketClosesForEventsBefore = now + await ResaleCutoff.GetAsync(_bufferSettings, ct);

        var query = _dbContext.ResaleListings
            .AsNoTracking()
            .Include(l => l.Event)
            .Include(l => l.Tier)
            .Where(l => l.ListingStatus == ListingStatus.Verified && !l.IsPrivate)
            .Where(l => l.Event.EventStartAt > marketClosesForEventsBefore)
            .Where(l => l.BundleId != null);

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            var cleanEvent = _sanitizer.SanitizeUserInput(eventName).ToLower();
            query = query.Where(l => l.Event.Name.ToLower().Contains(cleanEvent));
        }

        if (!string.IsNullOrWhiteSpace(tierName))
        {
            var cleanTier = _sanitizer.SanitizeUserInput(tierName).ToLower();
            query = query.Where(l => l.Tier.TierName.ToLower().Contains(cleanTier));
        }

        if (!string.IsNullOrWhiteSpace(zone))
        {
            var cleanZone = _sanitizer.SanitizeUserInput(zone).ToLower();
            query = query.Where(l => l.SeatZone != null && l.SeatZone.ToLower().Contains(cleanZone));
        }

        var candidates = await FilterByEventDay(query, eventDay, endExclusive).ToListAsync(ct);
        var result = new CopilotPairSearchResult();

        var bundles = candidates
            .Where(l => l.BundleId.HasValue)
            .GroupBy(l => new { l.EventId, BundleId = l.BundleId!.Value });

        foreach (var bundle in bundles)
        {
            var members = bundle.OrderBy(l => l.ResalePrice).ThenBy(l => l.Id).ToList();
            var isAllOrNothing = members.Any(m => m.IsBundleAllOrNothing);
            var declaredTotal = members.Max(m => m.BundleTotalTickets);
            var effectiveBundleCount = Math.Max(members.Count, declaredTotal);

            if (isAllOrNothing && (members.Count != 2 || effectiveBundleCount > 2))
            {
                if (members.Count > 2 || effectiveBundleCount > 2)
                {
                    var sample = members[0];
                    result.SkippedLargeAllOrNothingBundles.Add(new CopilotSkippedBundleDto
                    {
                        BundleId = bundle.Key.BundleId,
                        EventName = _sanitizer.SanitizeDatabaseContent(sample.Event.Name),
                        TierName = _sanitizer.SanitizeDatabaseContent(sample.Tier.TierName),
                        BundleTicketCount = effectiveBundleCount,
                        Reason = $"Gói {effectiveBundleCount} vé bắt buộc mua trọn cả gói, không thể tách lẻ 2 vé."
                    });
                }
                continue;
            }

            if (members.Count < 2)
                continue;

            CopilotPairSuggestionDto? bestPairForBundle = null;
            for (var i = 0; i < members.Count; i++)
            {
                for (var j = i + 1; j < members.Count; j++)
                {
                    var first = members[i];
                    var second = members[j];
                    var pairTotal = first.ResalePrice + second.ResalePrice;

                    if (maxTotalPrice.HasValue && maxTotalPrice.Value > 0 && pairTotal > maxTotalPrice.Value)
                        continue;

                    var (isAdjacent, adjacencyReason) = TryVerifyAdjacentSeats(first.SeatZone, second.SeatZone);
                    if (requireAdjacentSeats && !isAdjacent)
                        continue;

                    var candidatePair = new CopilotPairSuggestionDto
                    {
                        BundleId = bundle.Key.BundleId,
                        EventId = bundle.Key.EventId,
                        EventName = _sanitizer.SanitizeDatabaseContent(first.Event.Name),
                        TierName = _sanitizer.SanitizeDatabaseContent(first.Tier.TierName),
                        Venue = _sanitizer.SanitizeDatabaseContent(first.Event.Venue),
                        EventStartAt = first.Event.EventStartAt,
                        IsBundleAllOrNothing = isAllOrNothing,
                        BundleAvailableCount = members.Count,
                        AreSeatsAdjacent = isAdjacent,
                        AdjacencyReason = adjacencyReason,
                        TotalPrice = pairTotal,
                        Tickets =
                        [
                            MapToTicketDto(first, bundle.Key.BundleId, pairTotal, isAdjacent),
                            MapToTicketDto(second, bundle.Key.BundleId, pairTotal, isAdjacent)
                        ]
                    };

                    if (bestPairForBundle == null ||
                        (candidatePair.AreSeatsAdjacent && !bestPairForBundle.AreSeatsAdjacent) ||
                        (candidatePair.AreSeatsAdjacent == bestPairForBundle.AreSeatsAdjacent && candidatePair.TotalPrice < bestPairForBundle.TotalPrice))
                    {
                        bestPairForBundle = candidatePair;
                    }
                }
            }

            if (bestPairForBundle != null)
            {
                result.Pairs.Add(bestPairForBundle);
            }
        }

        var pairLimit = Math.Min(requestedTickets ?? MaxTicketsPerReply, MaxTicketsPerReply) / 2;
        result.HasMorePairs = result.Pairs.Count > pairLimit;
        result.Pairs = result.Pairs
            .OrderByDescending(p => p.AreSeatsAdjacent)
            .ThenBy(p => p.TotalPrice)
            .Take(pairLimit)
            .ToList();

        return result;
    }

    private CopilotTicketItemDto MapToTicketDto(
        ResaleListing l,
        Guid? pairGroupId = null,
        decimal? pairTotalPrice = null,
        bool areSeatsAdjacent = false) =>
        new()
        {
            ListingId = l.Id,
            EventId = l.EventId,
            EventName = _sanitizer.SanitizeDatabaseContent(l.Event.Name),
            TierName = _sanitizer.SanitizeDatabaseContent(l.Tier.TierName),
            SeatZone = l.SeatZone,
            ResalePrice = l.ResalePrice,
            OriginalPrice = l.OriginalPrice,
            DiscountPercentage = l.DiscountPercentage,
            EventStartAt = l.Event.EventStartAt,
            Venue = _sanitizer.SanitizeDatabaseContent(l.Event.Venue),
            BundleId = l.BundleId,
            IsBundleAllOrNothing = l.IsBundleAllOrNothing,
            BundleTotalTickets = l.BundleTotalTickets,
            PairGroupId = pairGroupId,
            PairTotalPrice = pairTotalPrice,
            AreSeatsAdjacent = areSeatsAdjacent
        };

    public static (bool IsAdjacent, string Reason) TryVerifyAdjacentSeats(string? seatZoneA, string? seatZoneB)
    {
        var a = ParseSeatCoordinates(seatZoneA);
        var b = ParseSeatCoordinates(seatZoneB);

        if (a.IsStanding || b.IsStanding)
            return (false, "Khu vực đứng/tự do không có ghế cố định liền nhau.");

        if (string.IsNullOrWhiteSpace(a.Zone) || string.IsNullOrWhiteSpace(b.Zone) ||
            string.IsNullOrWhiteSpace(a.Row) || string.IsNullOrWhiteSpace(b.Row) ||
            !a.SeatNumber.HasValue || !b.SeatNumber.HasValue)
        {
            return (false, "Dữ liệu khu, hàng và số ghế chưa đủ để xác minh ngồi cạnh nhau.");
        }

        if (!string.Equals(a.Zone, b.Zone, StringComparison.OrdinalIgnoreCase))
            return (false, "Hai vé không nằm cùng một khu vực.");

        if (!string.Equals(a.Row, b.Row, StringComparison.OrdinalIgnoreCase))
            return (false, "Hai vé không nằm cùng một hàng ghế.");

        if (Math.Abs(a.SeatNumber.Value - b.SeatNumber.Value) != 1)
            return (false, "Hai số ghế không kề nhau trên cùng hàng.");

        return (true, $"Đã xác minh liền ghế: {a.Zone}, hàng {a.Row}, ghế {Math.Min(a.SeatNumber.Value, b.SeatNumber.Value)} & {Math.Max(a.SeatNumber.Value, b.SeatNumber.Value)}.");
    }

    private static (string Zone, string Row, int? SeatNumber, bool IsStanding) ParseSeatCoordinates(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (string.Empty, string.Empty, null, false);

        var normalized = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"\s+", " ");
        var lower = normalized.ToLowerInvariant();
        if (lower.Contains("standing") || lower.Contains("tự do") || lower.Contains("tu do") ||
            (lower.Contains("ga") && !lower.Contains("hàng") && !lower.Contains("row") && !lower.Contains("dãy")))
        {
            return (normalized, string.Empty, null, true);
        }

        var rowMatch = System.Text.RegularExpressions.Regex.Match(
            normalized,
            @"(?:^|[\s,\-|/])(?:row|hàng|hang|dãy|day)\s*[:#]?\s*([A-Za-z0-9]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var seatMatch = System.Text.RegularExpressions.Regex.Match(
            normalized,
            @"(?:^|[\s,\-|/])(?:seat|ghế|ghe|số|so)\s*[:#]?\s*(?:[A-Za-z]\s*)?(\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (!seatMatch.Success && rowMatch.Success)
        {
            var afterRow = normalized[(rowMatch.Index + rowMatch.Length)..];
            seatMatch = System.Text.RegularExpressions.Regex.Match(
                afterRow,
                @"^(?:[\s,\-|/:]+)(?:[A-Za-z]{1,2}\s*)?(\d+)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        if (!rowMatch.Success || !seatMatch.Success)
        {
            return (normalized, string.Empty, null, false);
        }

        var row = rowMatch.Groups[1].Value.Trim().ToUpperInvariant();
        var seatNumber = int.TryParse(seatMatch.Groups[1].Value, out var parsedSeat) ? parsedSeat : (int?)null;

        var zonePrefix = normalized[..rowMatch.Index].Trim(' ', '-', ',', '|', '/');
        return (zonePrefix, row, seatNumber, false);
    }

    public Task<CopilotPriceCapResultDto> CheckPriceCapAsync(
        string tierName,
        decimal proposedPrice,
        string? eventName = null,
        CancellationToken ct = default)
    {
        return CheckPriceCapForLanguageAsync(tierName, proposedPrice, eventName, isEnglish: false, ct);
    }

    public async Task<CopilotPriceCapResultDto> CheckPriceCapForLanguageAsync(
        string tierName,
        decimal proposedPrice,
        string? eventName,
        bool isEnglish,
        CancellationToken ct = default)
    {
        var cleanTier = _sanitizer.SanitizeUserInput(tierName);
        var cleanTierLower = cleanTier.ToLower();
        var tierQuery = _dbContext.TicketTiers
            .AsNoTracking()
            .Include(t => t.Event)
            .Where(t => t.TierName.ToLower().Contains(cleanTierLower));

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            var cleanEventLower = _sanitizer.SanitizeUserInput(eventName).ToLower();
            tierQuery = tierQuery.Where(t => t.Event.Name.ToLower().Contains(cleanEventLower));
        }

        var tier = await tierQuery.FirstOrDefaultAsync(ct);
        if (tier == null)
        {
            return new CopilotPriceCapResultDto
            {
                TierName = cleanTier,
                ProposedPrice = proposedPrice,
                IsWithinCeiling = true,
                Message = isEnglish
                    ? $"Ticket tier '{cleanTier}' was not found in the system. Please verify the tier name."
                    : $"Không tìm thấy thông tin hạng vé '{cleanTier}' trong hệ thống. Vui lòng kiểm tra lại tên hạng vé."
            };
        }

        var markup = tier.Event.MaxResaleMarkupPercentage;
        var ceiling = ResaleListing.ComputePriceCeiling(tier.OriginalPrice, markup);
        var isWithin = proposedPrice <= ceiling;

        var message = isEnglish
            ? (isWithin
                ? $"The proposed price of {proposedPrice:N0} VND is valid and within the allowed price ceiling ({ceiling:N0} VND, original {tier.OriginalPrice:N0} VND + {markup:0.##}%)."
                : $"The proposed price of {proposedPrice:N0} VND exceeds the allowed ceiling of {ceiling:N0} VND (original {tier.OriginalPrice:N0} VND + {markup:0.##}%). This listing will be rejected.")
            : (isWithin
                ? $"Mức giá {proposedPrice:N0} đ hợp lệ, nằm trong trần giá cho phép ({ceiling:N0} đ, giá gốc {tier.OriginalPrice:N0} đ + {markup:0.##}%)."
                : $"Mức giá {proposedPrice:N0} đ vượt quá trần giá quy định {ceiling:N0} đ (giá gốc {tier.OriginalPrice:N0} đ + {markup:0.##}%). Hệ thống sẽ chặn đăng bán vé này.");

        return new CopilotPriceCapResultDto
        {
            TierName = tier.TierName,
            OriginalPrice = tier.OriginalPrice,
            ProposedPrice = proposedPrice,
            PriceCeiling = ceiling,
            MaxMarkupPercentage = markup,
            IsWithinCeiling = isWithin,
            Message = message
        };
    }

    public Task<CopilotChatResponse> ChatAsync(CopilotChatRequest request, CancellationToken ct = default)
    {
        var sanitizedInput = _sanitizer.SanitizeUserInput(request.Message);
        var intent = new CopilotSearchIntent(sanitizedInput, _clock.GetUtcNow());
        var quick = CopilotQuickSearch.Resolve(sanitizedInput, request, intent.Today, out var needsContext);
        return ChatAsync(request, sanitizedInput, intent, quick, needsContext, ct);
    }

    private static List<CopilotTicketItemDto> KeepTopPriceTier(List<CopilotTicketItemDto> tickets)
    {
        if (tickets.Count <= 1) return tickets;
        var topPrice = tickets[0].ResalePrice;
        return tickets.Where(t => t.ResalePrice == topPrice).ToList();
    }

    private async Task<CopilotChatResponse> RunQuickSearchAsync(CopilotQuickSearch quick, CopilotSearchIntent intent, CancellationToken ct)
    {
        var singlePriceOnly = quick.Sort != null && quick.Quantity == null;
        var limit = quick.Quantity ?? MaxTicketsPerReply;
        var result = await SearchTicketsAsync(null, null, null, null, quick.Sort ?? "DATE_ASC",
            limit, quick.Start, ct, quick.End);
        var tickets = singlePriceOnly ? KeepTopPriceTier(result.Tickets) : result.Tickets;
        var reply = intent.DescribeResults(tickets.Count, singlePriceOnly ? false : result.HasMore, MaxTicketsPerReply,
            eventDay: quick.Start, endExclusive: quick.End, requestedTickets: quick.Quantity);
        if (tickets.Count > 0 && quick.Sort != null)
        {
            var ticket = tickets[0];
            var cheapest = quick.Sort == "PRICE_ASC";
            var detail = tickets.Count == 1
                ? (intent.IsVietnamese
                    ? $"Vé có mức giá {(cheapest ? "thấp nhất" : "cao nhất")} là **{ticket.TierName}** của **{ticket.EventName}**, giá **{ticket.ResalePrice:N0} đ**."
                    : $"The {(cheapest ? "cheapest" : "most expensive")} ticket is **{ticket.TierName}** for **{ticket.EventName}** at **{ticket.ResalePrice:N0} VND**.")
                : (intent.IsVietnamese
                    ? $"Hiện có **{tickets.Count} vé** cùng mức giá {(cheapest ? "thấp nhất" : "cao nhất")} là **{ticket.ResalePrice:N0} đ**."
                    : $"There are **{tickets.Count} tickets** tied for the {(cheapest ? "cheapest" : "most expensive")} price at **{ticket.ResalePrice:N0} VND**.");
            reply = quick.Start == null && singlePriceOnly && !intent.AsksToday ? detail : $"{reply} {detail}";
        }
        return new CopilotChatResponse { Reply = reply, SuggestedTickets = tickets, ExecutedTools = ["SearchResaleTickets"] };
    }

    private async Task<CopilotChatResponse> ChatAsync(CopilotChatRequest request, string sanitizedInput,
        CopilotSearchIntent intent, CopilotQuickSearch? quick, bool needsContext, CancellationToken ct)
    {
        if (intent.DateQuestionOnly)
            return new CopilotChatResponse { Reply = intent.TodayReply };
        var supportMatch = CopilotSupportIntent.TryMatch(sanitizedInput, intent.IsVietnamese);
        if (supportMatch is { IsPureSupportIntent: true })
        {
            return new CopilotChatResponse
            {
                Reply = supportMatch.Reply,
                SupportAction = supportMatch.Action,
                ExecutedTools = ["SupportHandoff"]
            };
        }
        if (intent.NeedsSearch && intent.InvalidDate)
            return new CopilotChatResponse { Reply = intent.InvalidDateReply, SuggestedTickets = [], SupportAction = supportMatch?.Action };
        if (quick != null)
        {
            var quickRes = await RunQuickSearchAsync(quick, intent, ct);
            if (supportMatch is not null) quickRes.SupportAction = supportMatch.Action;
            return quickRes;
        }
        Task<CopilotChatResponse> WithoutModelAsync() => needsContext
            ? Task.FromResult(new CopilotChatResponse { Reply = intent.IsVietnamese
                ? "Bạn nhắc lại sự kiện hoặc hạng vé muốn tìm cùng với ngày diễn ra nhé."
                : "Which event or ticket tier should I search for, and on which date?" })
            : FallbackLocalIntentProcessingAsync(sanitizedInput, intent, ct);
        var isVietnamese = IsVietnameseInput(sanitizedInput);
        if (string.IsNullOrWhiteSpace(sanitizedInput))
        {
            return new CopilotChatResponse
            {
                Reply = isVietnamese
                    ? "Chào bạn! Tôi có thể giúp gì cho bạn trong việc tìm vé hoặc giải đáp chính sách giao dịch trên sàn TicketShield?"
                    : "Hi! How can I help you find event tickets or answer questions about TicketShield?"
            };
        }

        var apiKey = _options.Gemini.ApiKey;
        var configuredModel = string.IsNullOrWhiteSpace(_options.Gemini.Model) ? "gemini-flash-lite-latest" : _options.Gemini.Model;
        var baseUrl = string.IsNullOrWhiteSpace(_options.Gemini.BaseUrl) ? "https://generativelanguage.googleapis.com/v1beta" : _options.Gemini.BaseUrl;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("Gemini API key is not configured. Falling back to local offline search response.");
            return await WithoutModelAsync();
        }

        var candidateModels = new[] { configuredModel, "gemini-flash-lite-latest", "gemini-flash-latest" }
            .Distinct()
            .ToList();

        foreach (var model in candidateModels)
        {
            try
            {
                var executedTools = new List<string>();
                List<CopilotTicketItemDto>? suggestedTickets = null;
                CopilotPriceCapResultDto? priceCapInfo = null;

                var requestBody = BuildGeminiRequestBody(sanitizedInput, request, intent.Today);
                var url = $"{baseUrl.TrimEnd('/')}/models/{model}:generateContent";

                var reqMessage = new HttpRequestMessage(HttpMethod.Post, url);
                reqMessage.Headers.Add("X-goog-api-key", apiKey);
                reqMessage.Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json");

                var resp = await _httpClient.SendAsync(reqMessage, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var errContent = await resp.Content.ReadAsStringAsync(ct);
                    _logger.LogWarning("Gemini API ({Model}) error ({StatusCode}): {Error}", model, resp.StatusCode, errContent);
                    if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests || (int)resp.StatusCode == 503)
                    {
                        continue; // Thử model tiếp theo trong danh sách
                    }
                    return await WithoutModelAsync();
                }

                var respJson = await resp.Content.ReadAsStringAsync(ct);
                var root = JsonNode.Parse(respJson);
                var candidate = root?["candidates"]?[0];
                var candidateContent = candidate?["content"]?.AsObject();
                var parts = candidateContent?["parts"]?.AsArray();

                var replyText = new StringBuilder();
                JsonObject? functionCall = null;

                if (parts != null)
                {
                    foreach (var part in parts)
                    {
                        if (part?["text"] != null)
                        {
                            replyText.Append(part["text"]?.ToString());
                        }
                        else if (part?["functionCall"] != null)
                        {
                            functionCall = part["functionCall"]?.AsObject();
                        }
                    }
                }

                if (functionCall == null && (intent.NeedsSearch || needsContext))
                    return await WithoutModelAsync();

                // Xử lý Function Calling nếu Gemini yêu cầu
                if (functionCall != null)
                {
                    var fnName = functionCall["name"]?.ToString();
                    var fnArgs = functionCall["args"]?.AsObject();
                    var eventDay = intent.EventDay;
                    if (eventDay == null && DateOnly.TryParseExact(fnArgs?["eventDate"]?.ToString(), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var modelDay))
                        eventDay = modelDay;

                    if (fnName == "SearchResaleTickets")
                    {
                        executedTools.Add("SearchResaleTickets");
                        var eventName = fnArgs?["eventName"]?.ToString();
                        var tierName = fnArgs?["tierName"]?.ToString();
                        decimal? maxPrice = fnArgs?["maxPrice"] != null && decimal.TryParse(fnArgs["maxPrice"]?.ToString(), out var p) ? p : null;
                        var zone = fnArgs?["zone"]?.ToString();
                        var sortBy = fnArgs?["sortBy"]?.ToString();
                        int? limit = fnArgs?["limit"] != null && int.TryParse(fnArgs["limit"]?.ToString(), out var lmt) ? lmt : null;

                        var queryLower = sanitizedInput.ToLowerInvariant();
                        var hasExplicitQuantity = System.Text.RegularExpressions.Regex.IsMatch(queryLower, @"\b(\d+)\s*(v[eé]|tickets?)\b")
                            || queryLower.Contains("các vé") || queryLower.Contains("danh sách") || queryLower.Contains("những vé")
                            || queryLower.Contains("all tickets") || queryLower.Contains("list");

                        var isSingularSuperlative = (queryLower.Contains("cao nhất") || queryLower.Contains("đắt nhất")
                            || queryLower.Contains("cao tiền nhất") || queryLower.Contains("giá cao nhất")
                            || queryLower.Contains("rẻ nhất") || queryLower.Contains("thấp nhất")
                            || queryLower.Contains("giá rẻ nhất") || queryLower.Contains("giá thấp nhất")
                            || queryLower.Contains("highest priced") || queryLower.Contains("most expensive")
                            || queryLower.Contains("cheapest") || queryLower.Contains("lowest priced"))
                            && !hasExplicitQuantity;

                        var singlePriceOnly = false;
                        if (isSingularSuperlative)
                        {
                            singlePriceOnly = true;
                            limit = MaxTicketsPerReply;
                            if (queryLower.Contains("cao") || queryLower.Contains("đắt") || queryLower.Contains("highest") || queryLower.Contains("expensive"))
                            {
                                sortBy ??= "PRICE_DESC";
                            }
                            else if (queryLower.Contains("rẻ") || queryLower.Contains("thấp") || queryLower.Contains("cheap") || queryLower.Contains("lowest"))
                            {
                                sortBy ??= "PRICE_ASC";
                            }
                        }
                        else if ((sortBy == "PRICE_DESC" || sortBy == "PRICE_ASC") && !limit.HasValue && !hasExplicitQuantity)
                        {
                            singlePriceOnly = true;
                            limit = MaxTicketsPerReply;
                        }
                        else if (queryLower.Contains("rẻ") || queryLower.Contains("thấp") || queryLower.Contains("cheap") || queryLower.Contains("lowest"))
                        {
                            sortBy ??= "PRICE_ASC";
                        }
                        else if (queryLower.Contains("cao") || queryLower.Contains("đắt") || queryLower.Contains("highest") || queryLower.Contains("expensive"))
                        {
                            sortBy ??= "PRICE_DESC";
                        }

                        var search = await SearchTicketsAsync(eventName, tierName, maxPrice, zone, sortBy,
                            intent.RequestedTickets ?? limit, eventDay, ct, intent.EndExclusive);
                        suggestedTickets = singlePriceOnly ? KeepTopPriceTier(search.Tickets) : search.Tickets;

                        // Gửi dữ liệu cấu trúc về cho Gemini tự quyết định ngôn ngữ phản hồi
                        replyText.Clear();
                        var toolFollowUpReply = intent.UseLocalWording && intent.NeedsResultSummary(suggestedTickets.Count, MaxTicketsPerReply)
                            ? intent.DescribeResults(suggestedTickets.Count, search.HasMore, MaxTicketsPerReply, eventDay: eventDay)
                            : await CallGeminiWithFunctionResultAsync(
                                url, apiKey, requestBody, candidateContent, fnName, suggestedTickets, isEnglish: !isVietnamese, ct,
                                new { eventDay, requestedTickets = limit, shownTickets = suggestedTickets.Count, search.HasMore, displayLimit = MaxTicketsPerReply });
                        replyText.Append(toolFollowUpReply);
                    }
                    else if (fnName == "FindPairResaleTickets")
                    {
                        executedTools.Add("FindPairResaleTickets");
                        var eventName = fnArgs?["eventName"]?.ToString();
                        var tierName = fnArgs?["tierName"]?.ToString();
                        decimal? maxTotalPrice = fnArgs?["maxTotalPrice"] != null && decimal.TryParse(fnArgs["maxTotalPrice"]?.ToString(), out var mtp) ? mtp : null;
                        var zone = fnArgs?["zone"]?.ToString();
                        var requireAdjacent = fnArgs?["requireAdjacentSeats"] != null && bool.TryParse(fnArgs["requireAdjacentSeats"]?.ToString(), out var adj) && adj;

                        var pairResult = await FindPairsAsync(eventName, tierName, maxTotalPrice, zone, requireAdjacent,
                            intent.RequestedTickets, eventDay, ct, intent.EndExclusive);
                        suggestedTickets = pairResult.Pairs.SelectMany(p => p.Tickets).ToList();

                        replyText.Clear();
                        var toolFollowUpReply = intent.UseLocalWording && intent.NeedsResultSummary(suggestedTickets.Count, MaxTicketsPerReply)
                            ? DescribePairs(pairResult, intent)
                            : await CallGeminiWithFunctionResultAsync(
                                url, apiKey, requestBody, candidateContent, fnName, pairResult, isEnglish: !isVietnamese, ct,
                                new { eventDay, shownTickets = suggestedTickets.Count, pairResult.HasMorePairs, displayLimit = MaxTicketsPerReply });
                        replyText.Append(toolFollowUpReply);
                    }
                    else if (fnName == "CheckPriceCap")
                    {
                        executedTools.Add("CheckPriceCap");
                        var tierName = fnArgs?["tierName"]?.ToString() ?? string.Empty;
                        var proposedPrice = fnArgs?["proposedPrice"] != null && decimal.TryParse(fnArgs["proposedPrice"]?.ToString(), out var pp) ? pp : 0;
                        var eventName = fnArgs?["eventName"]?.ToString();

                        // Luồng Gemini API: truyền dữ liệu số trung lập không ép ngôn ngữ từ C# để Gemini tự viết theo ngôn ngữ người dùng
                        var neutralCapData = await EvaluatePriceCapDataAsync(tierName, proposedPrice, eventName, ct);
                        priceCapInfo = await CheckPriceCapForLanguageAsync(tierName, proposedPrice, eventName, isEnglish: !isVietnamese, ct);

                        replyText.Clear();
                        var toolFollowUpReply = await CallGeminiWithFunctionResultAsync(
                            url, apiKey, requestBody, candidateContent, fnName, neutralCapData, isEnglish: !isVietnamese, ct);
                        replyText.Append(toolFollowUpReply);
                    }
                }

                var finalReply = replyText.Length > 0
                    ? replyText.ToString()
                    : (isVietnamese ? "Tôi đã xử lý yêu cầu của bạn." : "I have processed your request.");

                return new CopilotChatResponse
                {
                    Reply = finalReply,
                    SuggestedTickets = suggestedTickets,
                    PriceCapInfo = priceCapInfo,
                    ExecutedTools = executedTools.Count > 0 ? executedTools : null
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to call Gemini API ({Model}) in TicketCopilotService", model);
            }
        }

        return await WithoutModelAsync();
    }

    public async IAsyncEnumerable<string> StreamChatAsync(CopilotChatRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var sanitizedInput = _sanitizer.SanitizeUserInput(request.Message);
        var intent = new CopilotSearchIntent(sanitizedInput, _clock.GetUtcNow());
        var quick = CopilotQuickSearch.Resolve(sanitizedInput, request, intent.Today, out var needsContext);
        if (intent.DateQuestionOnly || intent.NeedsSearch || quick != null || needsContext)
        {
            yield return (await ChatAsync(request, sanitizedInput, intent, quick, needsContext, ct)).Reply;
            yield break;
        }
        var isVietnamese = IsVietnameseInput(sanitizedInput);
        if (string.IsNullOrWhiteSpace(sanitizedInput))
        {
            yield return isVietnamese
                ? "Chào bạn! Tôi có thể giúp gì cho bạn?"
                : "Hi! How can I help you today?";
            yield break;
        }

        var apiKey = _options.Gemini.ApiKey;
        var model = string.IsNullOrWhiteSpace(_options.Gemini.Model) ? "gemini-flash-lite-latest" : _options.Gemini.Model;
        var baseUrl = string.IsNullOrWhiteSpace(_options.Gemini.BaseUrl) ? "https://generativelanguage.googleapis.com/v1beta" : _options.Gemini.BaseUrl;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            var fallback = await FallbackLocalIntentProcessingAsync(sanitizedInput, intent, ct);
            yield return fallback.Reply;
            yield break;
        }

        var url = $"{baseUrl.TrimEnd('/')}/models/{model}:streamGenerateContent?alt=sse";
        var requestBody = BuildGeminiRequestBody(sanitizedInput, request, intent.Today);

        var reqMessage = new HttpRequestMessage(HttpMethod.Post, url);
        reqMessage.Headers.Add("X-goog-api-key", apiKey);
        reqMessage.Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage? resp = null;
        try
        {
            resp = await _httpClient.SendAsync(reqMessage, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to establish SSE stream with Gemini");
        }

        if (resp == null || !resp.IsSuccessStatusCode)
        {
            var fallback = await ChatAsync(request, sanitizedInput, intent, quick, needsContext, ct);
            yield return fallback.Reply;
            yield break;
        }

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var tokensYielded = 0;
        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: "))
                continue;

            var jsonText = line["data: ".Length..].Trim();
            if (string.IsNullOrWhiteSpace(jsonText))
                continue;

            string? textChunk = null;
            try
            {
                var node = JsonNode.Parse(jsonText);
                textChunk = node?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.ToString();
            }
            catch
            {
                // Ignore parse errors on partial frames
            }

            if (!string.IsNullOrEmpty(textChunk))
            {
                tokensYielded++;
                yield return textChunk;
            }
        }

        // Nếu stream không sinh ra text token nào (do Gemini gọi functionCall hoặc stream trống),
        // tự động chuyển tiếp qua ChatAsync để thực thi tool và trả về lời thoại tự nhiên
        if (tokensYielded == 0)
        {
            var syncResult = await ChatAsync(request, sanitizedInput, intent, quick, needsContext, ct);
            if (!string.IsNullOrWhiteSpace(syncResult.Reply))
            {
                yield return syncResult.Reply;
            }
        }
    }

    private JsonObject BuildGeminiRequestBody(string prompt, CopilotChatRequest request, DateOnly today)
    {
        var contents = new JsonArray();

        var history = request.GetEffectiveHistory();
        if (history.Count > 0)
        {
            foreach (var msg in history.TakeLast(6))
            {
                var role = msg.Role.ToLowerInvariant() == "assistant" ? "model" : "user";
                contents.Add(new JsonObject
                {
                    ["role"] = role,
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = _sanitizer.SanitizeUserInput(msg.Content) } }
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(request.CurrentEventContext))
            prompt = $"Current event: {_sanitizer.SanitizeUserInput(request.CurrentEventContext)}\n{prompt}";

        contents.Add(new JsonObject
        {
            ["role"] = "user",
            ["parts"] = new JsonArray { new JsonObject { ["text"] = prompt } }
        });

        var toolsArray = new JsonArray
        {
            new JsonObject
            {
                ["function_declarations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "SearchResaleTickets",
                        ["description"] = "Search verified resale tickets currently available on the TicketShield marketplace by event name, tier name, max price, and seat zone.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["eventName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Event or artist name" },
                                ["eventDate"] = new JsonObject { ["type"] = "STRING", ["description"] = "Event start date in Vietnam (YYYY-MM-DD). Omit unless the user asks for a specific day." },
                                ["tierName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Ticket tier name (e.g., VIP, GA, Standard)" },
                                ["maxPrice"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Maximum price in VND" },
                                ["zone"] = new JsonObject { ["type"] = "STRING", ["description"] = "Seat zone or section (e.g., Zone A, Zone B)" },
                                ["sortBy"] = new JsonObject { ["type"] = "STRING", ["description"] = "Sort order: 'PRICE_DESC' (most expensive), 'PRICE_ASC' (cheapest), 'DATE_ASC' (soonest)" },
                                ["limit"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Number of individual tickets the user requested, before display limits. Use 1 for a single cheapest or most expensive ticket." }
                            }
                        }
                    },
                    new JsonObject
                    {
                        ["name"] = "FindPairResaleTickets",
                        ["description"] = "Find an eligible pair of 2 verified resale tickets sharing the same bundle so they can be bought together in one checkout order, enforcing all-or-nothing rules and verifying adjacent seats when requested.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["eventName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Event or artist name" },
                                ["eventDate"] = new JsonObject { ["type"] = "STRING", ["description"] = "Event start date in Vietnam (YYYY-MM-DD). Omit unless the user asks for a specific day." },
                                ["tierName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Ticket tier name" },
                                ["maxTotalPrice"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Maximum combined budget for both tickets in VND" },
                                ["zone"] = new JsonObject { ["type"] = "STRING", ["description"] = "Preferred seat zone" },
                                ["requireAdjacentSeats"] = new JsonObject { ["type"] = "BOOLEAN", ["description"] = "Set true when the buyer asks for adjacent / side-by-side seats" }
                            }
                        }
                    },
                    new JsonObject
                    {
                        ["name"] = "CheckPriceCap",
                        ["description"] = "Check whether a proposed resale price stays within the organizer Fair-Price Cap policy.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["tierName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Ticket tier name to check" },
                                ["proposedPrice"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Proposed resale price in VND" },
                                ["eventName"] = new JsonObject { ["type"] = "STRING", ["description"] = "Optional event name" }
                            },
                            ["required"] = new JsonArray { "tierName", "proposedPrice" }
                        }
                    }
                }
            }
        };

        return new JsonObject
        {
            ["system_instruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = $"{SystemInstructionText}\nToday's date in Vietnam (UTC+7) is {today:yyyy-MM-dd}." } }
            },
            ["contents"] = contents,
            ["tools"] = toolsArray
        };
    }

    private async Task<string> CallGeminiWithFunctionResultAsync(
        string url,
        string apiKey,
        JsonObject originalRequestBody,
        JsonObject? modelContent,
        string functionName,
        object? resultData,
        bool isEnglish,
        CancellationToken ct,
        object? searchFacts = null)
    {
        try
        {
            var contents = originalRequestBody["contents"]?.AsArray();
            if (contents == null) return "Đã tìm thấy thông tin vé phù hợp với yêu cầu của bạn trên hệ thống.";

            // 1. Ghi nhận lượt của model chứa functionCall (giữ nguyên thoughtSignature và id của Gemini)
            if (modelContent != null)
            {
                contents.Add(modelContent.DeepClone());
            }

            // 2. Ghi nhận lượt phản hồi kết quả hàm (Gemini v1beta yêu cầu role: "user")
            var contentNode = JsonNode.Parse(JsonSerializer.Serialize(resultData)) ?? new JsonObject();
            var functionResult = new JsonObject { ["name"] = functionName, ["content"] = contentNode };
            if (searchFacts != null) functionResult["searchFacts"] = JsonSerializer.SerializeToNode(searchFacts);
            var functionResponsePart = new JsonObject
            {
                ["functionResponse"] = new JsonObject
                {
                    ["name"] = functionName,
                    ["response"] = functionResult
                }
            };

            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray { functionResponsePart }
            });

            var reqMessage = new HttpRequestMessage(HttpMethod.Post, url);
            reqMessage.Headers.Add("X-goog-api-key", apiKey);
            reqMessage.Content = new StringContent(originalRequestBody.ToJsonString(), Encoding.UTF8, "application/json");

            var resp = await _httpClient.SendAsync(reqMessage, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("Gemini follow-up error ({StatusCode}): {Error}", resp.StatusCode, err);
                
                if (resultData is List<CopilotTicketItemDto> tickets && tickets.Count > 0)
                {
                    var top = tickets[0];
                    if (isEnglish)
                    {
                        return tickets.Count == 1
                            ? $"The best priced ticket currently available is **{top.TierName}** for **{top.EventName}** at **{top.ResalePrice:N0} VND**."
                            : $"There are currently {tickets.Count} tickets available ranging from **{tickets.Min(t => t.ResalePrice):N0} VND** to **{tickets.Max(t => t.ResalePrice):N0} VND**.";
                    }
                    return tickets.Count == 1
                        ? $"Hiện vé có giá tốt nhất trên sàn là hạng **{top.TierName}** của sự kiện **{top.EventName}** với giá **{top.ResalePrice:N0} đ**."
                        : $"Hiện trên sàn đang có sẵn {tickets.Count} vé với mức giá từ **{tickets.Min(t => t.ResalePrice):N0} đ** đến **{tickets.Max(t => t.ResalePrice):N0} đ**.";
                }

                if (resultData is CopilotPriceCapResultDto cap)
                {
                    return cap.Message;
                }

                return isEnglish
                    ? "Found matching ticket information on TicketShield."
                    : "Đã tìm thấy thông tin vé phù hợp với yêu cầu của bạn trên hệ thống TicketShield.";
            }

            var respJson = await resp.Content.ReadAsStringAsync(ct);
            var root = JsonNode.Parse(respJson);
            return root?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.ToString() 
                ?? (isEnglish ? "Found matching ticket information on TicketShield." : "Đã tìm thấy thông tin vé phù hợp với yêu cầu của bạn trên hệ thống.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during Gemini follow-up function result call");
            if (resultData is List<CopilotTicketItemDto> tickets && tickets.Count > 0)
            {
                var top = tickets[0];
                if (isEnglish)
                {
                    return tickets.Count == 1
                        ? $"The best priced ticket currently available is **{top.TierName}** for **{top.EventName}** at **{top.ResalePrice:N0} VND**."
                        : $"There are currently {tickets.Count} tickets available ranging from **{tickets.Min(t => t.ResalePrice):N0} VND** to **{tickets.Max(t => t.ResalePrice):N0} VND**.";
                }
                return tickets.Count == 1
                    ? $"Hiện vé có giá tốt nhất trên sàn là hạng **{top.TierName}** của sự kiện **{top.EventName}** với giá **{top.ResalePrice:N0} đ**."
                    : $"Hiện trên sàn đang có sẵn {tickets.Count} vé với mức giá từ **{tickets.Min(t => t.ResalePrice):N0} đ** đến **{tickets.Max(t => t.ResalePrice):N0} đ**.";
            }
            return isEnglish
                ? "Found matching information on TicketShield."
                : "Đã tìm thấy thông tin theo yêu cầu của bạn trên hệ thống TicketShield.";
        }
    }

    private async Task<object> EvaluatePriceCapDataAsync(
        string tierName,
        decimal proposedPrice,
        string? eventName,
        CancellationToken ct)
    {
        var cleanTier = _sanitizer.SanitizeUserInput(tierName);
        var cleanTierLower = cleanTier.ToLower();
        var tierQuery = _dbContext.TicketTiers
            .AsNoTracking()
            .Include(t => t.Event)
            .Where(t => t.TierName.ToLower().Contains(cleanTierLower));

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            var cleanEventLower = _sanitizer.SanitizeUserInput(eventName).ToLower();
            tierQuery = tierQuery.Where(t => t.Event.Name.ToLower().Contains(cleanEventLower));
        }

        var tier = await tierQuery.FirstOrDefaultAsync(ct);
        if (tier == null)
        {
            return new
            {
                found = false,
                tierName = cleanTier,
                proposedPrice,
                isWithinCeiling = true
            };
        }

        var markup = tier.Event.MaxResaleMarkupPercentage;
        var ceiling = ResaleListing.ComputePriceCeiling(tier.OriginalPrice, markup);
        return new
        {
            found = true,
            eventName = _sanitizer.SanitizeDatabaseContent(tier.Event.Name),
            tierName = tier.TierName,
            originalPrice = tier.OriginalPrice,
            proposedPrice,
            priceCeiling = ceiling,
            maxMarkupPercentage = markup,
            isWithinCeiling = proposedPrice <= ceiling
        };
    }

    private static string DescribePairs(CopilotPairSearchResult pairRes, CopilotSearchIntent intent)
    {
        var isVietnamese = intent.IsVietnamese;
        string reply;
        if (pairRes.Pairs.Count > 0)
        {
            var topPair = pairRes.Pairs[0];
            var seatsDesc = string.Join(" & ", topPair.Tickets.Select(t => t.SeatZone ?? t.TierName));
            var skipNote = pairRes.SkippedLargeAllOrNothingBundles.Count > 0
                ? (isVietnamese
                    ? $" Lưu ý có gói {pairRes.SkippedLargeAllOrNothingBundles[0].BundleTicketCount} vé bắt buộc mua trọn nên mình đã chọn cặp khác hợp lệ."
                    : $" Note: a {pairRes.SkippedLargeAllOrNothingBundles[0].BundleTicketCount}-ticket all-or-nothing bundle was skipped.")
                : string.Empty;
            var adjNote = topPair.AreSeatsAdjacent
                ? (isVietnamese ? " (đã xác minh liền ghế)." : " (verified adjacent seats).")
                : ".";
            reply = isVietnamese
                ? $"Đã tìm thấy cặp 2 vé cùng gói cho **{topPair.EventName}** ({seatsDesc}) với tổng giá **{topPair.TotalPrice:N0} đ**{adjNote}{skipNote}"
                : $"Found an eligible 2-ticket bundle pair for **{topPair.EventName}** ({seatsDesc}) totaling **{topPair.TotalPrice:N0} VND**{adjNote}{skipNote}";
        }
        else if (pairRes.SkippedLargeAllOrNothingBundles.Count > 0)
        {
            var skipped = pairRes.SkippedLargeAllOrNothingBundles[0];
            reply = isVietnamese
                ? $"Vé tìm thấy thuộc gói {skipped.BundleTicketCount} vé bắt buộc mua trọn nên không thể tách lẻ 2 vé, và hiện chưa có cặp vé khác phù hợp."
                : $"Matching tickets belong to a {skipped.BundleTicketCount}-ticket all-or-nothing bundle that cannot be split into 2 tickets, and no other eligible pair is available.";
        }
        else
        {
            reply = isVietnamese
                ? "Hiện chưa có cặp 2 vé cùng bundle đáp ứng đầy đủ điều kiện bạn yêu cầu."
                : "No eligible 2-ticket bundle pair matching your criteria is currently available.";
        }
        if (!intent.NeedsResultSummary(pairRes.Pairs.Count * 2, MaxTicketsPerReply)) return reply;
        var summary = intent.DescribeResults(pairRes.Pairs.Count * 2, pairRes.HasMorePairs, MaxTicketsPerReply, pairs: true);
        return pairRes.Pairs.Count == 0 && pairRes.SkippedLargeAllOrNothingBundles.Count == 0 ? summary : $"{summary} {reply}";
    }

    private async Task<CopilotChatResponse> FallbackLocalIntentProcessingAsync(string query, CopilotSearchIntent intent, CancellationToken ct)
    {
        var isVietnamese = IsVietnameseInput(query);
        var lower = query.ToLowerInvariant();
        var isPairIntent = lower.Contains("cặp") || lower.Contains("cap ve") || System.Text.RegularExpressions.Regex.IsMatch(lower, @"\b2\s+v[eé]\b")
            || lower.Contains("hai vé") || lower.Contains("hai ve")
            || lower.Contains("pair") || lower.Contains("two tickets")
            || lower.Contains("ngồi cạnh") || lower.Contains("liền ghế") || lower.Contains("adjacent");

        if (isPairIntent)
        {
            string? eventFilter = null;
            if (lower.Contains("anh trai") || lower.Contains("say hi"))
                eventFilter = "Anh Trai Say Hi";

            var requireAdjacent = lower.Contains("cạnh") || lower.Contains("liền") || lower.Contains("adjacent") || lower.Contains("next to each other");
            var pairRes = await FindPairsAsync(eventFilter, null, null, null, requireAdjacent, intent.RequestedTickets, intent.EventDay, ct, intent.EndExclusive);
            var flattened = pairRes.Pairs.SelectMany(p => p.Tickets).ToList();

            return new CopilotChatResponse
            {
                Reply = DescribePairs(pairRes, intent),
                SuggestedTickets = flattened,
                ExecutedTools = ["FindPairResaleTickets"]
            };
        }
        var isSearchIntent = lower.Contains("tìm") || lower.Contains("tim")
            || lower.Contains("mua") || lower.Contains("vé") || lower.Contains("ve")
            || lower.Contains("giá") || lower.Contains("gia") || lower.Contains("ticket")
            || lower.Contains("show") || lower.Contains("concert") || lower.Contains("say hi")
            || lower.Contains("anh trai") || lower.Contains("cao") || lower.Contains("đắt") || lower.Contains("rẻ")
            || lower.Contains("find") || lower.Contains("search") || lower.Contains("buy")
            || lower.Contains("cheap") || lower.Contains("expensive") || lower.Contains("highest")
            || lower.Contains("lowest") || lower.Contains("price");

        if (isSearchIntent || intent.NeedsSearch)
        {
            string? eventFilter = null;
            if (lower.Contains("anh trai") || lower.Contains("say hi"))
            {
                eventFilter = "Anh Trai Say Hi";
            }

            var hasExplicitQuantity = System.Text.RegularExpressions.Regex.IsMatch(lower, @"\b(\d+)\s*(v[eé]|tickets?)\b")
                || lower.Contains("các vé") || lower.Contains("danh sách") || lower.Contains("những vé")
                || lower.Contains("tickets") || lower.Contains("list");

            string? sortBy = null;
            int? limit = null;
            var singlePriceOnly = false;
            if (lower.Contains("cao nhất") || lower.Contains("đắt nhất") || lower.Contains("cao tiền") || lower.Contains("giá cao")
                || lower.Contains("highest") || lower.Contains("most expensive") || lower.Contains("priciest"))
            {
                sortBy = "PRICE_DESC";
                if (!hasExplicitQuantity)
                {
                    singlePriceOnly = true;
                    limit = MaxTicketsPerReply;
                }
            }
            else if (lower.Contains("rẻ nhất") || lower.Contains("thấp nhất") || lower.Contains("giá rẻ")
                || lower.Contains("cheapest") || lower.Contains("lowest") || lower.Contains("best price"))
            {
                sortBy = "PRICE_ASC";
                if (!hasExplicitQuantity)
                {
                    singlePriceOnly = true;
                    limit = MaxTicketsPerReply;
                }
            }

            var search = await SearchTicketsAsync(eventFilter, null, null, null, sortBy,
                intent.RequestedTickets ?? limit, intent.EventDay, ct, intent.EndExclusive);
            var tickets = singlePriceOnly ? KeepTopPriceTier(search.Tickets) : search.Tickets;
            if (intent.NeedsResultSummary(tickets.Count, MaxTicketsPerReply))
            {
                return new CopilotChatResponse
                {
                    Reply = intent.DescribeResults(tickets.Count, search.HasMore, MaxTicketsPerReply),
                    SuggestedTickets = tickets,
                    ExecutedTools = ["SearchResaleTickets"]
                };
            }
            if (tickets.Count > 0)
            {
                string replyMsg;
                if (tickets.Count == 1 && sortBy == "PRICE_DESC")
                {
                    var topTicket = tickets[0];
                    replyMsg = isVietnamese
                        ? $"Vé có mức giá cao nhất hiện tại là hạng **{topTicket.TierName}** của sự kiện **{topTicket.EventName}** với giá **{topTicket.ResalePrice:N0} đ**."
                        : $"The highest priced ticket currently available is **{topTicket.TierName}** for **{topTicket.EventName}** at **{topTicket.ResalePrice:N0} VND**.";
                }
                else if (tickets.Count == 1 && sortBy == "PRICE_ASC")
                {
                    var lowestTicket = tickets[0];
                    replyMsg = isVietnamese
                        ? $"Hiện vé có mức giá tốt nhất trên sàn là hạng **{lowestTicket.TierName}** của sự kiện **{lowestTicket.EventName}** với giá **{lowestTicket.ResalePrice:N0} đ**."
                        : $"The best priced ticket currently available is **{lowestTicket.TierName}** for **{lowestTicket.EventName}** at **{lowestTicket.ResalePrice:N0} VND**.";
                }
                else
                {
                    replyMsg = isVietnamese
                        ? $"Hiện sàn đang có sẵn {tickets.Count} vé với mức giá từ **{tickets.Min(t => t.ResalePrice):N0} đ** đến **{tickets.Max(t => t.ResalePrice):N0} đ**, bạn tham khảo danh sách bên dưới nhé."
                        : $"Found {tickets.Count} tickets available ranging from **{tickets.Min(t => t.ResalePrice):N0} VND** to **{tickets.Max(t => t.ResalePrice):N0} VND**.";
                }

                return new CopilotChatResponse
                {
                    Reply = replyMsg,
                    SuggestedTickets = tickets,
                    ExecutedTools = new List<string> { "SearchResaleTickets" }
                };
            }

            return new CopilotChatResponse
            {
                Reply = isVietnamese
                    ? "Hiện tại không tìm thấy vé phù hợp theo yêu cầu của bạn trên hệ thống."
                    : "No matching tickets found on the marketplace at the moment.",
                SuggestedTickets = tickets,
                ExecutedTools = new List<string> { "SearchResaleTickets" }
            };
        }

        return new CopilotChatResponse
        {
            Reply = isVietnamese
                ? "TicketShield là sàn chuyển nhượng vé an toàn: Người mua được cấp vé mới chính chủ 100% từ Ban tổ chức, tiền mua được giữ an toàn và chỉ giải ngân cho người bán sau 24 giờ kể từ lúc chuyển vé (hoặc sớm hơn khi người mua quét vé vào cổng)."
                : "TicketShield is a secure resale ticket marketplace: Buyers receive official newly re-issued tickets, and funds are safely protected in escrow until event completion."
        };
    }
}
