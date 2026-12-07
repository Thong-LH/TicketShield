using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
