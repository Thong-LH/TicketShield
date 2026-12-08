using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TicketShield.Application.Common.Models.Copilot;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services.Copilot;
using Xunit;

namespace TicketShield.UnitTests.Services.Copilot;

public class TicketCopilotToolCallingTests : IDisposable
{
    private readonly TicketShieldDbContext _dbContext;
    private readonly TicketCopilotService _service;
    private readonly Guid _eventId = Guid.NewGuid();
    private readonly Guid _tierId = Guid.NewGuid();

    public TicketCopilotToolCallingTests()
    {
        var dbOptions = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _dbContext = new TicketShieldDbContext(dbOptions);
        var sanitizer = new PromptSanitizer();
        var assistantOptions = Options.Create(new AiAssistantOptions
        {
            Provider = "Gemini",
            Gemini = new GeminiOptions { ApiKey = "" }
        });

        _service = new TicketCopilotService(
            _dbContext,
            sanitizer,
            assistantOptions,
            new HttpClient(),
            NullLogger<TicketCopilotService>.Instance);

        SeedTestData();
    }

    private void SeedTestData()
    {
        var ev = new Event
        {
            Id = _eventId,
            Name = "Anh Trai Say Hi Concert 2026",
            Venue = "Vạn Phúc City, TP. Thủ Đức",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(7),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(7).AddHours(4),
            MaxResaleMarkupPercentage = 20m,
            Status = "UPCOMING"
        };

        var tier = new TicketTier
        {
            Id = _tierId,
            EventId = _eventId,
            TierName = "VIP A",
            OriginalPrice = 2000000m
        };

        var listingValid = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = _eventId,
            TierId = _tierId,
            TicketId = Guid.NewGuid(),
            SellerId = Guid.NewGuid(),
            OriginalTicketCode = "ATSH-VIP-001",
            OriginalPrice = 2000000m,
            ResalePrice = 2200000m,
            AppliedMarkupPercentage = 20m,
            ListingStatus = ListingStatus.Verified,
            IsPrivate = false,
            SeatZone = "Khán đài A"
        };

        // Listing của sự kiện sắp diễn ra trong 1 tiếng (vi phạm luật đóng sàn BR-L04)
        var nearEventId = Guid.NewGuid();
        var nearEvent = new Event
        {
            Id = nearEventId,
            Name = "Near Event Closing Soon",
            Venue = "SVĐ Mỹ Đình",
            EventStartAt = DateTimeOffset.UtcNow.AddHours(1),
            EventEndAt = DateTimeOffset.UtcNow.AddHours(4),
            MaxResaleMarkupPercentage = 10m
        };

        var nearTierId = Guid.NewGuid();
        var nearTier = new TicketTier
        {
            Id = nearTierId,
            EventId = nearEventId,
            TierName = "Standard",
            OriginalPrice = 500000m
        };

        var listingExpiredCutoff = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = nearEventId,
            TierId = nearTierId,
            TicketId = Guid.NewGuid(),
            SellerId = Guid.NewGuid(),
            OriginalTicketCode = "NEAR-001",
            OriginalPrice = 500000m,
            ResalePrice = 500000m,
            ListingStatus = ListingStatus.Verified,
            IsPrivate = false
        };

        _dbContext.Events.AddRange(ev, nearEvent);
        _dbContext.TicketTiers.AddRange(tier, nearTier);
        _dbContext.ResaleListings.AddRange(listingValid, listingExpiredCutoff);
        _dbContext.SaveChanges();
    }

    [Fact]
    public async Task CheckPriceCapAsync_WhenWithinCeiling_ReturnsValid()
    {
        // VIP A giá gốc 2.000.000, markup 20% -> trần 2.400.000
        var result = await _service.CheckPriceCapAsync("VIP A", 2300000m);

        Assert.True(result.IsWithinCeiling);
        Assert.Equal(2000000m, result.OriginalPrice);
        Assert.Equal(2400000m, result.PriceCeiling);
        Assert.Contains("hợp lệ", result.Message);
    }

    [Fact]
    public async Task CheckPriceCapAsync_WhenExceedsCeiling_ReturnsViolation()
    {
        // Đề xuất 2.500.000 > trần 2.400.000
        var result = await _service.CheckPriceCapAsync("VIP A", 2500000m);

        Assert.False(result.IsWithinCeiling);
        Assert.Contains("vượt quá trần giá", result.Message);
    }

    [Fact]
    public async Task SearchResaleTicketsAsync_WhenEventWithinCutoff2Hours_ExcludesFromResults()
    {
        // Vé của nearEvent diễn ra trong 1h tới bắt buộc phải bị loại bỏ theo BR-L04
        var tickets = await _service.SearchResaleTicketsAsync(null, null, null, null);

        Assert.NotEmpty(tickets);
        Assert.DoesNotContain(tickets, t => t.EventName == "Near Event Closing Soon");
        Assert.Contains(tickets, t => t.EventName == "Anh Trai Say Hi Concert 2026");
    }

    [Fact]
    public async Task SearchResaleTicketsAsync_FilterByMaxPriceAndTier_ReturnsMatchingTickets()
    {
        var tickets = await _service.SearchResaleTicketsAsync("Anh Trai", "VIP", 2500000m, "Khán đài A");

        Assert.Single(tickets);
        var t = tickets[0];
        Assert.Equal("VIP A", t.TierName);
        Assert.Equal(2200000m, t.ResalePrice);
        Assert.Equal("Khán đài A", t.SeatZone);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(0, 5)]
    [InlineData(20, 5)]
    [InlineData(1, 1)]
    public async Task SearchResaleTicketsAsync_ReplyLimit_RespectsRequestedCountUpToFive(int? limit, int expectedCount)
    {
        var bundleId = Guid.NewGuid();
        for (var seat = 1; seat <= 7; seat++)
        {
            _dbContext.ResaleListings.Add(CreatePairListing(Guid.NewGuid(), bundleId, false, $"ZoneLimit - Seat {seat}"));
        }
        await _dbContext.SaveChangesAsync();

        var tickets = await _service.SearchResaleTicketsAsync(null, null, null, "ZoneLimit", limit: limit);

        Assert.Equal(expectedCount, tickets.Count);
    }

    [Fact]
    public async Task ChatAsync_ReplyLimit_ReturnsTwoCompletePairsWhenThreeAreAvailable()
    {
        for (var i = 0; i < 3; i++)
        {
            var bundleId = Guid.NewGuid();
            _dbContext.ResaleListings.AddRange(
                CreatePairListing(Guid.NewGuid(), bundleId, true, "ZonePair - Row A - Seat 1"),
                CreatePairListing(Guid.NewGuid(), bundleId, true, "ZonePair - Row A - Seat 2"));
        }
        await _dbContext.SaveChangesAsync();

        var response = await _service.ChatAsync(new CopilotChatRequest { Message = "Tìm cặp vé" });

        Assert.NotNull(response.SuggestedTickets);
        Assert.Equal(4, response.SuggestedTickets.Count);
        var pairs = response.SuggestedTickets.GroupBy(ticket => ticket.PairGroupId).ToList();
        Assert.Equal(2, pairs.Count);
        Assert.All(pairs, pair =>
        {
            Assert.NotNull(pair.Key);
            Assert.Equal(2, pair.Count());
        });
    }

    // 00:05 on 1 January in Vietnam, while the UTC calendar is still in December.
    private static readonly DateTimeOffset CalendarNow = new(2030, 12, 31, 17, 5, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset TomorrowStart = new(2031, 1, 1, 17, 0, 0, TimeSpan.Zero);

    private TicketCopilotService CreateCalendarService(HttpClient client, string apiKey = "") =>
        new(_dbContext, new PromptSanitizer(),
            Options.Create(new AiAssistantOptions { Gemini = new GeminiOptions { ApiKey = apiKey } }),
            client, NullLogger<TicketCopilotService>.Instance, clock: new MutableTimeProvider(CalendarNow));

    private void AddEventTickets(DateTimeOffset startUtc, int count, decimal price, bool paired = false)
    {
        var ev = new Event { Id = Guid.NewGuid(), Name = "Calendar Concert", Venue = "Hà Nội",
            EventStartAt = startUtc, EventEndAt = startUtc.AddHours(2) };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "GA", OriginalPrice = price };
        _dbContext.Events.Add(ev);
        _dbContext.TicketTiers.Add(tier);
        var bundle = Guid.NewGuid();
        for (var seat = 1; seat <= count; seat++)
        {
            var listing = CreatePairListing(Guid.NewGuid(), bundle, paired, $"Zone A - Row B - Seat {seat}", price);
            listing.EventId = ev.Id;
            listing.TierId = tier.Id;
            if (!paired) listing.BundleId = null;
            _dbContext.ResaleListings.Add(listing);
        }
    }

    [Theory]
    [InlineData("cheapest ticket", 100)]
    [InlineData("vé mắc nhất", 900)]
    public async Task QuickSearch_PriceExtremesReadListingsWithoutCallingGemini(string message, int expectedPrice)
    {
        AddEventTickets(CalendarNow.AddHours(6), 1, 100);
        AddEventTickets(CalendarNow.AddHours(7), 1, 900);
        await _dbContext.SaveChangesAsync();
        var calls = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => { calls++; throw new InvalidOperationException(); }));
        var result = await CreateCalendarService(client, "unit-test-key").ChatAsync(new() { Message = message });
        Assert.Equal(expectedPrice, Assert.Single(result.SuggestedTickets!).ResalePrice);
        Assert.Contains("Calendar Concert", result.Reply);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task QuickSearch_CheapestWithTiedPrices_ReturnsOnlySingleBestPriceTier()
    {
        AddEventTickets(CalendarNow.AddHours(6), 2, 100);
        AddEventTickets(CalendarNow.AddHours(6), 1, 120);
        AddEventTickets(CalendarNow.AddHours(6), 2, 150);
        await _dbContext.SaveChangesAsync();
        var calls = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => { calls++; throw new InvalidOperationException(); }));
        var result = await CreateCalendarService(client, "unit-test-key").ChatAsync(new() { Message = "vé rẻ nhất" });

        Assert.Equal(2, result.SuggestedTickets!.Count);
        Assert.All(result.SuggestedTickets, t => Assert.Equal(100m, t.ResalePrice));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ChatAsync_GeminiSuperlativeWithLimitFive_FiltersToSingleBestPriceTier()
    {
        AddEventTickets(CalendarNow.AddHours(6), 2, 100);
        AddEventTickets(CalendarNow.AddHours(6), 1, 120);
        AddEventTickets(CalendarNow.AddHours(6), 2, 150);
        await _dbContext.SaveChangesAsync();

        var callIndex = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) =>
        {
            callIndex++;
            var json = callIndex == 1
                ? """{"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"SearchResaleTickets","args":{"sortBy":"PRICE_ASC","limit":5}}}]}}]}"""
                : """{"candidates":[{"content":{"role":"model","parts":[{"text":"Hiện có 2 vé rẻ nhất cùng giá 100 đ."}]}}]}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }));

        var result = await CreateCalendarService(client, "unit-test-key").ChatAsync(new() { Message = "vé rẻ nhất của bạn" });

        Assert.Equal(2, callIndex);
        Assert.Equal(2, result.SuggestedTickets!.Count);
        Assert.All(result.SuggestedTickets, t => Assert.Equal(100m, t.ResalePrice));
    }

    [Fact]
    public async Task QuickSearch_WeekUsesVietnamMondayBoundaryBeforeLimiting()
    {
        var nextMonday = TomorrowStart.AddDays(4);
        AddEventTickets(CalendarNow.AddHours(5), 1, 100);
        AddEventTickets(nextMonday.AddMinutes(-1), 1, 200);
        AddEventTickets(nextMonday, 6, 10);
        await _dbContext.SaveChangesAsync();
        var calls = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => { calls++; throw new InvalidOperationException(); }));
        var service = CreateCalendarService(client, "unit-test-key");
        var result = await service.ChatAsync(new() { Message = "Vé diễn ra trong tuần này" });
        Assert.Equal(2, result.SuggestedTickets!.Count);
        Assert.All(result.SuggestedTickets, t => Assert.True(t.EventStartAt < nextMonday));
        Assert.Contains("05/01/2031", result.Reply);
        var next = await service.ChatAsync(new() { Message = "tickets next week" });
        Assert.Equal(5, next.SuggestedTickets!.Count);
        Assert.All(next.SuggestedTickets, t => Assert.Equal(nextMonday, t.EventStartAt));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task QuickSearch_TomorrowFollowUpKeepsPriceOrderAndStreamsSameAnswer()
    {
        AddEventTickets(TomorrowStart, 1, 300);
        AddEventTickets(TomorrowStart, 1, 600);
        await _dbContext.SaveChangesAsync();
        var calls = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => { calls++; throw new InvalidOperationException(); }));
        var service = CreateCalendarService(client, "unit-test-key");
        var request = new CopilotChatRequest { Message = "Mai thì sao?", History = [new() { Role = "user", Content = "vé mắc nhất hôm nay" }] };
        var result = await service.ChatAsync(request);
        Assert.Equal(600m, Assert.Single(result.SuggestedTickets!).ResalePrice);
        Assert.Contains("02/01/2031", result.Reply);
        var streamed = new System.Text.StringBuilder();
        await foreach (var chunk in service.StreamChatAsync(request)) streamed.Append(chunk);
        Assert.Equal(result.Reply, streamed.ToString());
        Assert.Equal("Hôm nay là ngày 01/01/2031.", (await service.ChatAsync(new() { Message = "Hôm nay ngày nào?" })).Reply);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task QuickSearch_ScopedFollowUpKeepsHistoryForGemini()
    {
        string? payload = null;
        using var client = new HttpClient(new StubGeminiHttpHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            const string json = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"SearchResaleTickets","args":{"tierName":"VIP"}}}]}}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        }));
        AddEventTickets(TomorrowStart, 1, 100); // GA, outside the previous VIP scope.
        await _dbContext.SaveChangesAsync();
        var result = await CreateCalendarService(client, "unit-test-key").ChatAsync(new() {
            Message = "Mai ra sao?", History = [new() { Role = "user", Content = "VIP tickets today" }]
        });
        Assert.Contains("VIP tickets today", payload);
        Assert.Empty(result.SuggestedTickets!);
    }

    [Fact]
    public async Task QuickContext_OfflineFollowUpAsksForScopeWhenHistoryHasAnUnsupportedConstraint()
    {
        AddEventTickets(TomorrowStart, 1, 100);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var result = await CreateCalendarService(client).ChatAsync(new() {
            Message = "Mai ra sao?", History = [new() { Role = "user", Content = "Vé VIP dưới 1 triệu hôm nay" }]
        });
        Assert.Null(result.SuggestedTickets);
        Assert.Contains("hạng vé", result.Reply);
    }

    [Fact]
    public async Task QuickContext_CombinedDateAndQuantityUsesLocalResultsAndKeepsTheFiveTicketExplanation()
    {
        AddEventTickets(TomorrowStart, 6, 100);
        await _dbContext.SaveChangesAsync();
        var calls = 0;
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => { calls++; throw new InvalidOperationException(); }));
        var result = await CreateCalendarService(client, "unit-test-key").ChatAsync(new() {
            Message = "Hôm nay là ngày mấy, cho tôi 20 vé diễn ra vào ngày mai"
        });
        Assert.Equal(5, result.SuggestedTickets!.Count);
        Assert.Contains("01/01/2031", result.Reply);
        Assert.Contains("02/01/2031", result.Reply);
        Assert.Contains("tối đa 5 vé", result.Reply);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ChatAsync_Calendar_UsesVietnamDayBeforeLimitAndExplainsCapEvenIfGeminiAsksForOne()
    {
        AddEventTickets(TomorrowStart.AddTicks(-1), 6, 100);
        AddEventTickets(TomorrowStart, 1, 200);
        AddEventTickets(TomorrowStart.AddDays(1).AddTicks(-1), 5, 300);
        AddEventTickets(TomorrowStart.AddDays(1), 6, 100);
        await _dbContext.SaveChangesAsync();

        string? modelRequest = null;
        using var client = new HttpClient(new StubGeminiHttpHandler(async (request, ct) =>
        {
            modelRequest = await request.Content!.ReadAsStringAsync(ct);
            const string response = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"SearchResaleTickets","args":{"eventDate":"2025-02-24","limit":1}}}]}}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(response) };
        }));
        var service = CreateCalendarService(client, "unit-test-key");
        var result = await service.ChatAsync(new CopilotChatRequest { Message = "Hôm nay là ngày mấy, cho tôi 20 vé hạng GA diễn ra vào ngày mai" });

        Assert.Contains("2031-01-01", modelRequest);
        Assert.Contains("01/01/2031", result.Reply);
        Assert.Contains("02/01/2031", result.Reply);
        Assert.Contains("tối đa 5 vé", result.Reply);
        Assert.Equal(5, result.SuggestedTickets!.Count);
        Assert.Contains(result.SuggestedTickets, t => t.EventStartAt == TomorrowStart);
        Assert.All(result.SuggestedTickets, t => Assert.InRange(t.EventStartAt, TomorrowStart, TomorrowStart.AddDays(1).AddTicks(-1)));
    }

    [Fact]
    public async Task ChatAsync_Calendar_OfflineReturnsNoCardsForTomorrowWhenOnlyLaterTicketsExist()
    {
        AddEventTickets(TomorrowStart.AddDays(7), 2, 100);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var result = await CreateCalendarService(client).ChatAsync(new CopilotChatRequest
            { Message = "Hôm nay là ngày mấy, cho tôi vé diễn ra vào ngày mai" });

        Assert.Empty(result.SuggestedTickets!);
        Assert.Contains("01/01/2031", result.Reply);
        Assert.Contains("chưa có vé", result.Reply);
        Assert.Contains("02/01/2031", result.Reply);
    }

    [Fact]
    public async Task ChatAsync_Calendar_ExplicitDateExplainsWhenOnlyThreeOfTwentyTicketsMatch()
    {
        AddEventTickets(TomorrowStart, 3, 100);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var result = await CreateCalendarService(client).ChatAsync(new CopilotChatRequest
            { Message = "Cho tôi 20 vé ngày 02/01/2031" });

        Assert.Equal(3, result.SuggestedTickets!.Count);
        Assert.Contains("chỉ có 3 vé", result.Reply);
        Assert.Contains("02/01/2031", result.Reply);
        Assert.DoesNotContain("tối đa", result.Reply);
    }

    [Fact]
    public async Task ChatAsync_Calendar_PairsRespectTodayAndMarketCutoff()
    {
        AddEventTickets(CalendarNow.AddHours(2), 2, 100, paired: true);
        AddEventTickets(CalendarNow.AddHours(5), 2, 200, paired: true);
        AddEventTickets(TomorrowStart, 2, 100, paired: true);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var result = await CreateCalendarService(client).ChatAsync(new CopilotChatRequest { Message = "Tìm cặp vé hôm nay" });

        Assert.Equal(2, result.SuggestedTickets!.Count);
        Assert.All(result.SuggestedTickets, t => Assert.Equal(CalendarNow.AddHours(5), t.EventStartAt));
        Assert.Single(result.SuggestedTickets.GroupBy(t => t.PairGroupId));
        Assert.Contains("01/01/2031", result.Reply);
    }

    [Fact]
    public async Task ChatAsync_Calendar_DateOnlyUsesLocalClockForStreamingAndNormalChat()
    {
        using var client = new HttpClient(new StubGeminiHttpHandler((_, _) => throw new InvalidOperationException()));
        var service = CreateCalendarService(client, "unit-test-key");
        var request = new CopilotChatRequest { Message = "What is today's date?" };
        var reply = await service.ChatAsync(request);
        var streamed = new System.Text.StringBuilder();
        await foreach (var text in service.StreamChatAsync(request)) streamed.Append(text);
        Assert.Equal("Today is 2031-01-01.", reply.Reply);
        Assert.Equal(reply.Reply, streamed.ToString());
    }

    [Theory]
    [InlineData(5, "Hiện chỉ có 5 vé phù hợp")]
    [InlineData(6, "Đây là 5 vé phù hợp")]
    public async Task StreamChatAsync_QuantityExplanation_DistinguishesExactStockFromTruncation(int inventory, string expected)
    {
        AddEventTickets(TomorrowStart, inventory, 200);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var service = CreateCalendarService(client);
        var request = new CopilotChatRequest { Message = "Cho tôi 20 chiếc vé ngày 2031-01-02" };
        var reply = new System.Text.StringBuilder();
        await foreach (var text in service.StreamChatAsync(request)) reply.Append(text);
        Assert.Contains(expected, reply.ToString());
        Assert.Contains("tối đa 5 vé", reply.ToString());
        Assert.Contains("02/01/2031", reply.ToString());
    }

    [Fact]
    public async Task ChatAsync_InvalidEventDate_AsksForCorrectionWithoutSuggestingOtherDates()
    {
        AddEventTickets(TomorrowStart, 1, 100);
        await _dbContext.SaveChangesAsync();
        using var client = new HttpClient();
        var result = await CreateCalendarService(client).ChatAsync(new CopilotChatRequest { Message = "Tìm vé ngày 31/02/2031" });
        Assert.Empty(result.SuggestedTickets!);
        Assert.Contains("Ngày này không hợp lệ", result.Reply);
    }

    [Theory]
    [InlineData("tìm vé concert rẻ nhất", true)]
    [InlineData("tim ve gia re", true)]
    [InlineData("Find tickets for concert", false)]
    [InlineData("Show me cheap VIP tickets", false)]
    [InlineData("Check price cap for VIP", false)]
    public void IsVietnameseInput_CorrectlyClassifiesLanguage(string input, bool expectedIsVietnamese)
    {
        var result = TicketCopilotService.IsVietnameseInput(input);
        Assert.Equal(expectedIsVietnamese, result);
    }

    [Fact]
    public async Task ChatAsync_EnglishSearchQuery_ReturnsEnglishResponse()
    {
        var request = new TicketShield.Application.Common.Models.Copilot.CopilotChatRequest
        {
            Message = "Find cheap tickets"
        };

        var response = await _service.ChatAsync(request);

        Assert.NotNull(response.Reply);
        // Kiểm tra output là tiếng Anh, không chứa tiếng Việt
        Assert.Contains("ticket", response.Reply.ToLowerInvariant());
        Assert.DoesNotContain("hiện sàn đang có", response.Reply.ToLowerInvariant());
        Assert.DoesNotContain("chào bạn", response.Reply.ToLowerInvariant());
    }

    [Fact]
    public async Task ChatAsync_VietnameseSearchQuery_ReturnsVietnameseResponse()
    {
        var request = new TicketShield.Application.Common.Models.Copilot.CopilotChatRequest
        {
            Message = "tìm vé rẻ nhất"
        };

        var response = await _service.ChatAsync(request);

        Assert.NotNull(response.Reply);
        // Kiểm tra output là tiếng Việt
        Assert.Contains("vé", response.Reply.ToLowerInvariant());
        Assert.Contains("mức giá", response.Reply.ToLowerInvariant());
    }

    [Fact]
    public async Task CheckPriceCap_English_ReturnsEnglishMessage()
    {
        var result = await _service.CheckPriceCapForLanguageAsync("VIP A", 2300000m, null, isEnglish: true);

        Assert.True(result.IsWithinCeiling);
        Assert.Contains("valid and within the allowed price ceiling", result.Message);
        Assert.Contains("VND", result.Message);
    }

    [Fact]
    public async Task CheckPriceCap_Vietnamese_ReturnsVietnameseMessage()
    {
        var result = await _service.CheckPriceCapForLanguageAsync("VIP A", 2300000m, null, isEnglish: false);

        Assert.True(result.IsWithinCeiling);
        Assert.Contains("hợp lệ", result.Message);
        Assert.Contains("đ", result.Message);
    }

    [Fact]
    public async Task ChatAsync_JapanesePrompt_LiveToolCalling_PreservesJapaneseReplyAndNeutralPayload()
    {
        const string expectedJapaneseReply = "VIP Aの上限価格は2,750,000 VNDです。2,300,000 VNDは上限内です。";
        var capturedPayloads = new List<string>();
        var callIndex = 0;

        using var handler = new StubGeminiHttpHandler(async (request, _) =>
        {
            if (request.Content != null)
            {
                capturedPayloads.Add(await request.Content.ReadAsStringAsync());
            }

            callIndex++;
            var json = callIndex == 1
                ? """
                  {
                    "candidates": [
                      {
                        "content": {
                          "role": "model",
                          "parts": [
                            {
                              "functionCall": {
                                "name": "CheckPriceCap",
                                "args": {
                                  "tierName": "VIP A",
                                  "proposedPrice": 2300000
                                }
                              }
                            }
                          ]
                        }
                      }
                    ]
                  }
                  """
                : $$"""
                  {
                    "candidates": [
                      {
                        "content": {
                          "role": "model",
                          "parts": [
                            { "text": "{{expectedJapaneseReply}}" }
                          ]
                        }
                      }
                    ]
                  }
                  """;

            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var options = Microsoft.Extensions.Options.Options.Create(new AiAssistantOptions
        {
            Gemini = new GeminiOptions
            {
                ApiKey = "unit-test-key",
                Model = "gemini-2.5-flash"
            }
        });

        var service = new TicketShield.Infrastructure.Services.Copilot.TicketCopilotService(
            _dbContext,
            new PromptSanitizer(),
            options,
            httpClient,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TicketShield.Infrastructure.Services.Copilot.TicketCopilotService>.Instance);

        var response = await service.ChatAsync(new TicketShield.Application.Common.Models.Copilot.CopilotChatRequest
        {
            Message = "VIP Aを2,300,000 VNDで売ってもいいですか？"
        });

        Assert.Equal(expectedJapaneseReply, response.Reply);
        Assert.Equal(2, capturedPayloads.Count);
        Assert.Contains("CheckPriceCap", capturedPayloads[1]);
        Assert.Contains("\"isWithinCeiling\":true", capturedPayloads[1]);
        Assert.DoesNotContain("hợp lệ", capturedPayloads[1]);
        Assert.DoesNotContain("is valid", capturedPayloads[1]);
    }

    [Fact]
    public async Task FindPairResaleTicketsAsync_ExactTwoTicketAllOrNothingBundle_ReturnsValidPair()
    {
        var bundleId = Guid.NewGuid();
        _dbContext.ResaleListings.AddRange(
            CreatePairListing(Guid.NewGuid(), bundleId, isAllOrNothing: true, seatZone: "ZonePairExact - Row B - Seat 10", resalePrice: 1800000m),
            CreatePairListing(Guid.NewGuid(), bundleId, isAllOrNothing: true, seatZone: "ZonePairExact - Row B - Seat 11", resalePrice: 1850000m));
        await _dbContext.SaveChangesAsync();

        var result = await _service.FindPairResaleTicketsAsync(null, null, null, "ZonePairExact");

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(bundleId, pair.BundleId);
        Assert.True(pair.IsBundleAllOrNothing);
        Assert.Equal(2, pair.BundleAvailableCount);
        Assert.Equal(2, pair.Tickets.Count);
        Assert.True(pair.AreSeatsAdjacent);
        Assert.Equal(3650000m, pair.TotalPrice);
    }

    [Fact]
    public async Task FindPairResaleTicketsAsync_TwoFromThreeTicketSplitAllowedBundle_ReturnsValidPair()
    {
        var bundleId = Guid.NewGuid();
        _dbContext.ResaleListings.AddRange(
            CreatePairListing(Guid.NewGuid(), bundleId, isAllOrNothing: false, seatZone: "ZoneSplit3 - Row C - Seat 1", resalePrice: 1900000m),
            CreatePairListing(Guid.NewGuid(), bundleId, isAllOrNothing: false, seatZone: "ZoneSplit3 - Row C - Seat 2", resalePrice: 1950000m),
            CreatePairListing(Guid.NewGuid(), bundleId, isAllOrNothing: false, seatZone: "ZoneSplit3 - Row C - Seat 3", resalePrice: 2100000m));
        await _dbContext.SaveChangesAsync();

        var result = await _service.FindPairResaleTicketsAsync(null, null, null, "ZoneSplit3");

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(bundleId, pair.BundleId);
        Assert.False(pair.IsBundleAllOrNothing);
        Assert.Equal(3, pair.BundleAvailableCount);
        Assert.Equal(2, pair.Tickets.Count);
        Assert.All(pair.Tickets, t => Assert.Equal(bundleId, t.PairGroupId));
    }

    [Fact]
    public async Task FindPairResaleTicketsAsync_LargeAllOrNothingBundle_SkippedAndExplained()
    {
        var largeBundleId = Guid.NewGuid();
        var validBundleId = Guid.NewGuid();
        _dbContext.ResaleListings.AddRange(
            CreatePairListing(Guid.NewGuid(), largeBundleId, isAllOrNothing: true, seatZone: "ZoneSkipLarge - Row D - Seat 1"),
            CreatePairListing(Guid.NewGuid(), largeBundleId, isAllOrNothing: true, seatZone: "ZoneSkipLarge - Row D - Seat 2"),
            CreatePairListing(Guid.NewGuid(), largeBundleId, isAllOrNothing: true, seatZone: "ZoneSkipLarge - Row D - Seat 3"),
            CreatePairListing(Guid.NewGuid(), validBundleId, isAllOrNothing: true, seatZone: "ZoneSkipLarge - Row E - Seat 4"),
            CreatePairListing(Guid.NewGuid(), validBundleId, isAllOrNothing: true, seatZone: "ZoneSkipLarge - Row E - Seat 5"));
        await _dbContext.SaveChangesAsync();

        var result = await _service.FindPairResaleTicketsAsync(null, null, null, "ZoneSkipLarge");

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(validBundleId, pair.BundleId);

        var skipped = Assert.Single(result.SkippedLargeAllOrNothingBundles);
        Assert.Equal(largeBundleId, skipped.BundleId);
        Assert.Equal(3, skipped.BundleTicketCount);
    }

    [Fact]
    public async Task FindPairResaleTicketsAsync_DifferentBundlesOrNoBundleId_NeverPaired()
    {
        _dbContext.ResaleListings.AddRange(
            new ResaleListing
            {
                Id = Guid.NewGuid(),
                SellerId = Guid.NewGuid(),
                EventId = _eventId,
                TierId = _tierId,
                BundleId = null,
                IsBundleAllOrNothing = false,
                OriginalTicketCode = "ORIG-NOBND1",
                ResalePrice = 2000000m,
                OriginalPrice = 2500000m,
                AppliedMarkupPercentage = 0m,
                ListingStatus = ListingStatus.Verified,
                SeatZone = "ZoneIsolated - Row F - Seat 1"
            },
            CreatePairListing(Guid.NewGuid(), Guid.NewGuid(), isAllOrNothing: false, seatZone: "ZoneIsolated - Row F - Seat 2"),
            CreatePairListing(Guid.NewGuid(), Guid.NewGuid(), isAllOrNothing: false, seatZone: "ZoneIsolated - Row F - Seat 3"));
        await _dbContext.SaveChangesAsync();

        var result = await _service.FindPairResaleTicketsAsync(null, null, null, "ZoneIsolated");

        Assert.Empty(result.Pairs);
    }

    [Fact]
    public async Task TryVerifyAdjacentSeats_AndRequireAdjacentFlag_StrictConsecutiveVerification()
    {
        Assert.False(TicketShield.Infrastructure.Services.Copilot.TicketCopilotService.TryVerifyAdjacentSeats("Zone A", "Zone A").IsAdjacent);
        Assert.False(TicketShield.Infrastructure.Services.Copilot.TicketCopilotService.TryVerifyAdjacentSeats("Khu A - Hang 3 - Ghe 12", "Khu A - Hang 4 - Ghe 13").IsAdjacent);
        Assert.False(TicketShield.Infrastructure.Services.Copilot.TicketCopilotService.TryVerifyAdjacentSeats("Khu A - Hang B - Ghe 10", "Khu A - Hang B - Ghe 12").IsAdjacent);
        Assert.True(TicketShield.Infrastructure.Services.Copilot.TicketCopilotService.TryVerifyAdjacentSeats("Khu A - Hang B - A10", "Khu A - Hang B - A11").IsAdjacent);

        var nonAdjacentBundleId = Guid.NewGuid();
        var adjacentBundleId = Guid.NewGuid();
        _dbContext.ResaleListings.AddRange(
            CreatePairListing(Guid.NewGuid(), nonAdjacentBundleId, isAllOrNothing: false, seatZone: "ZoneAdjOnly"),
            CreatePairListing(Guid.NewGuid(), nonAdjacentBundleId, isAllOrNothing: false, seatZone: "ZoneAdjOnly"),
            CreatePairListing(Guid.NewGuid(), adjacentBundleId, isAllOrNothing: false, seatZone: "ZoneAdjOnly - Row 1 - Seat 5"),
            CreatePairListing(Guid.NewGuid(), adjacentBundleId, isAllOrNothing: false, seatZone: "ZoneAdjOnly - Row 1 - Seat 6"));
        await _dbContext.SaveChangesAsync();

        var result = await _service.FindPairResaleTicketsAsync(null, null, null, "ZoneAdjOnly", requireAdjacentSeats: true);

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(adjacentBundleId, pair.BundleId);
        Assert.True(pair.AreSeatsAdjacent);
    }

    private ResaleListing CreatePairListing(
        Guid id,
        Guid bundleId,
        bool isAllOrNothing,
        string? seatZone,
        decimal resalePrice = 2000000m,
        ListingStatus status = ListingStatus.Verified) => new()
    {
        Id = id,
        SellerId = Guid.NewGuid(),
        EventId = _eventId,
        TierId = _tierId,
        BundleId = bundleId,
        IsBundleAllOrNothing = isAllOrNothing,
        OriginalTicketCode = $"ORIG-{id.ToString("N")[..6]}",
        ResalePrice = resalePrice,
        OriginalPrice = 2500000m,
        AppliedMarkupPercentage = 0m,
        ListingStatus = status,
        SeatZone = seatZone
    };

    private sealed class StubGeminiHttpHandler(
        Func<System.Net.Http.HttpRequestMessage, CancellationToken, Task<System.Net.Http.HttpResponseMessage>> responder)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request, cancellationToken);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }
}
