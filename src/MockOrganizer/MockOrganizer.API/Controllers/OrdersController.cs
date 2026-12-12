using TicketShield.AntiBot.Verification;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MockOrganizer.API.AntiBotScoring;
using MockOrganizer.API.Data;
using MockOrganizer.API.Entities;
using MockOrganizer.API.Models;
using MockOrganizer.API.Resale;
using MockOrganizer.API.Services;

namespace MockOrganizer.API.Controllers;

[ApiController]
[Route("api/organizer/orders")]
public class OrdersController(
    OrganizerDbContext db,
    IServerTransactionTelemetryService telemetryService,
    ISessionTokenService sessionTokenService,
    IReplayGuardService replayGuardService,
    ILogger<OrdersController> logger,
    IRedisSlidingWindowService? slidingWindowService = null,
    ResaleOptions? resaleOptions = null,
    TimeProvider? clock = null,
    TicketShield.AntiBot.Verification.ChallengeVerificationService? cartVerifier = null,
    IAntiBotViolationTracker? violationTracker = null,
    IOptions<AntiBotScoringOptions>? antiBotOptions = null)
    : ControllerBase
{
    private const int MaxRetries = 3;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// GET /api/organizer/orders/session?tierId={tierId}
    /// Cấp phát session token chứa timestamp server phục vụ đo time_to_checkout (BE-PIPE-8.2.1).
    /// </summary>
    [HttpGet("session")]
    public IActionResult CreateSession([FromQuery] Guid tierId)
    {
        if (tierId == Guid.Empty)
            return BadRequest(new { message = "TierId must not be empty." });

        var now = _clock.GetUtcNow();
        var (token, nonce, issuedAt, expiresInSeconds) = sessionTokenService.GenerateSessionTokenWithNonce(tierId, now, 300);
        return Ok(new SessionTokenResponse(
            SessionToken: token,
            TierId: tierId,
            IssuedAtUtc: issuedAt,
            ExpiresInSeconds: expiresInSeconds,
            Nonce: nonce
        ));
    }

    /// <summary>
    /// GET /api/organizer/orders/session/refresh?tierId={tierId}&amp;previousToken={previousToken}
    /// Cấp lại Nonce mới nhưng bảo toàn SessionStart gốc cho Challenge retry.
    /// </summary>
    [HttpGet("session/refresh")]
    public IActionResult RefreshSession([FromQuery] Guid tierId, [FromQuery] string? previousToken = null)
    {
        if (tierId == Guid.Empty)
            return BadRequest(new { message = "TierId must not be empty." });

        var now = _clock.GetUtcNow();
        DateTimeOffset? preservedStart = null;
        var nextRefreshCount = 0;

        if (!string.IsNullOrWhiteSpace(previousToken))
        {
            var prev = sessionTokenService.ValidateSessionTokenV2(previousToken);
            if (prev.IsValid && (prev.TierId == Guid.Empty || prev.TierId == tierId))
            {
                if (prev.RefreshCount >= 3)
                {
                    return StatusCode(StatusCodes.Status429TooManyRequests, new
                    {
                        code = "RefreshLimitExceeded",
                        message = "The booking session has reached the maximum number of refresh attempts (3). Please reload the page."
                    });
                }

                preservedStart = prev.SessionStart != default ? prev.SessionStart : prev.IssuedAt;
                nextRefreshCount = prev.RefreshCount + 1;
            }
        }

        var (token, nonce, issuedAt, _, expiresInSeconds) = sessionTokenService.GenerateSessionTokenV3(
            tierId, preservedStart, now, nextRefreshCount, 300);

        return Ok(new SessionTokenResponse(
            SessionToken: token,
            TierId: tierId,
            IssuedAtUtc: issuedAt,
            ExpiresInSeconds: expiresInSeconds,
            Nonce: nonce
        ));
    }

    /// <summary>
    /// POST /api/organizer/orders/checkout
    /// Lock trừ tồn kho nguyên tử và tạo đơn hàng sơ cấp.
    /// Việc chấm điểm Anti-Bot được xử lý duy nhất tại AntiBot Gateway.
    /// </summary>
    [HttpPost("checkout/cart")]
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(
        [FromBody] CheckoutRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ResolvedDeviceFingerprint))
            request.DeviceFingerprint = Request?.Headers["X-Device-Fingerprint"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(request.ResolvedDeviceFingerprint))
            return BadRequest(new { code = "CheckoutContextMissing", message = "Please try checkout again." });

        if (request.Quantity <= 0)
            return BadRequest(new { message = "Quantity must be greater than 0." });

        var isCart = string.Equals(Request?.Path.Value?.TrimEnd('/'), "/api/organizer/orders/checkout/cart", StringComparison.OrdinalIgnoreCase);
        var lines = new List<CheckoutLine> { new(request.TierId, request.Quantity, request.SessionToken) };
        var cartNonces = new List<string>();
        if (isCart)
        {
            if (request.AdditionalItems is not { Count: > 0 })
                return BadRequest(new { message = "Cart items are required." });
            lines.AddRange(request.AdditionalItems);
            if (lines.Any(line => line == null || line.TierId == Guid.Empty || line.Quantity <= 0)
                || lines.Select(line => line.TierId).Distinct().Count() != lines.Count
                || lines.Sum(line => (long)line.Quantity) > int.MaxValue)
                return BadRequest(new { message = "Invalid cart quantities or duplicate ticket tiers." });

            // 1. Xác thực HMAC của MỌI line token trong giỏ và kiểm tra chống trùng Nonce trước khi đụng Redis
            foreach (var line in lines)
            {
                var session = sessionTokenService.ValidateSessionTokenV2(line.SessionToken);
                if (!session.IsValid || session.TierId != line.TierId || string.IsNullOrEmpty(session.Nonce))
                    return Conflict(new { code = "InvalidSession", message = "Invalid checkout session." });

                if (line.TierId == request.TierId && request.Telemetry?.Nonce != null && request.Telemetry.Nonce != session.Nonce)
                    return Conflict(new { code = "InvalidSession", message = "Cryptographic Nonce mismatch between Session Token and Telemetry payload." });

                cartNonces.Add(session.Nonce);
            }

            // Kiểm tra chống trùng Nonce trong cùng một request giỏ hàng
            if (cartNonces.Distinct().Count() != cartNonces.Count)
            {
                return Conflict(new { code = ReplayRejectionCodes.DuplicateNonce, message = "Duplicate session tokens detected in cart." });
            }
        }
        else if (request.AdditionalItems != null)
            return BadRequest(new { message = "Use cart checkout for multiple tiers." });

        // 2. Chặn Replay phân tầng:
        // Nếu Gateway đã kiểm tra và xác thực Nonce (X-AntiBot-Nonce-Verified: True), Gateway đã claim rootNonce!
        // MockOrganizer CHỈ claim nguyên tử các Nonce của dòng vé phụ (cartNonces.Skip(1))
        // Nếu request gọi Direct (thiếu header), MockOrganizer tự claim rootNonce và dòng phụ.
        var isNonceVerifiedByGateway = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Nonce-Verified", out var nonceVerified) == true
            && string.Equals(nonceVerified, "True", StringComparison.OrdinalIgnoreCase);

        if (!isNonceVerifiedByGateway)
        {
            var replayResult = await replayGuardService.ValidateAsync(request, ct);
            if (!replayResult.IsAllowed)
            {
                logger.LogWarning(
                    "Checkout REJECTED by ReplayGuard. Code={Code}, TierId={TierId}",
                    replayResult.Code, request.TierId);

                if (replayResult.Code == ReplayRejectionCodes.ServiceUnavailable)
                {
                    Response.Headers.RetryAfter = "3";
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = replayResult.Message, code = replayResult.Code });
                }

                return Conflict(new { message = replayResult.Message, code = replayResult.Code });
            }

            // Nếu là Cart Direct: tiêu thụ nguyên tử các dòng vé phụ còn lại
            if (isCart && cartNonces.Count > 1)
            {
                var additionalClaim = await replayGuardService.ClaimNoncesAsync(cartNonces.Skip(1), ct);
                if (!additionalClaim.IsAllowed)
                {
                    logger.LogWarning("Checkout REJECTED for additional lines by ReplayGuard. Code={Code}", additionalClaim.Code);
                    if (additionalClaim.Code == ReplayRejectionCodes.ServiceUnavailable)
                    {
                        Response.Headers.RetryAfter = "3";
                        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = additionalClaim.Message, code = additionalClaim.Code });
                    }
                    return Conflict(new { message = additionalClaim.Message, code = additionalClaim.Code });
                }
            }
        }
        else if (isCart && cartNonces.Count > 1)
        {
            // Request qua Gateway: Gateway đã claim rootNonce, Backend claim nguyên tử các dòng vé phụ
            var additionalClaim = await replayGuardService.ClaimNoncesAsync(cartNonces.Skip(1), ct);
            if (!additionalClaim.IsAllowed)
            {
                logger.LogWarning("Checkout REJECTED for additional lines by ReplayGuard via Gateway. Code={Code}", additionalClaim.Code);
                if (additionalClaim.Code == ReplayRejectionCodes.ServiceUnavailable)
                {
                    Response.Headers.RetryAfter = "3";
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = additionalClaim.Message, code = additionalClaim.Code });
                }
                return Conflict(new { message = additionalClaim.Message, code = additionalClaim.Code });
            }
        }

        var clientIp = HttpContext?.Request?.Headers["X-Forwarded-For"].FirstOrDefault()
            ?? HttpContext?.Connection?.RemoteIpAddress?.ToString();

        // SCRUM-403: Kiểm tra bộ đếm vi phạm và thời gian Cooldown trước khi xử lý (Technical Memo v5)
        if (violationTracker != null)
        {
            var currentStatus = await violationTracker.GetViolationStatusAsync(
                request.SessionToken, request.ResolvedDeviceFingerprint, clientIp, ct);

            if (currentStatus.RetryAfterSeconds > 0)
            {
                Response.Headers["Retry-After"] = currentStatus.RetryAfterSeconds.ToString();
                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    message = currentStatus.IsHardCutoff
                        ? "The booking session has been canceled for exceeding the 5-point violation threshold. Please try again in 15 minutes."
                        : $"Retries are temporarily blocked ({currentStatus.Score} violation points). Please wait {currentStatus.RetryAfterSeconds} seconds.",
                    decision = "Block",
                    violationScore = currentStatus.Score,
                    cooldownSeconds = currentStatus.CooldownSeconds,
                    retryAfterSeconds = currentStatus.RetryAfterSeconds,
                    isHardCutoff = currentStatus.IsHardCutoff
                });
            }
        }

        // MockOrganizer KHÔNG tự chấm ONNX nữa: việc chấm điểm chỉ diễn ra tại AntiBot Gateway.
        var isVerifiedByGateway = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Verified", out var gatewayVerified) == true
            && string.Equals(gatewayVerified, "True", StringComparison.OrdinalIgnoreCase);

        var requireGatewayVerification = antiBotOptions?.Value.RequireGatewayVerification ?? false;
        if (requireGatewayVerification && !isVerifiedByGateway)
        {
            logger.LogWarning("Checkout REJECTED: missing X-AntiBot-Verified header from AntiBot Gateway.");
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = "GatewayVerificationRequired",
                message = "Checkout requests must pass through TicketShield Anti-Bot Gateway."
            });
        }

        var gatewayScore = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Score", out var scoreHeader) == true
            && float.TryParse(scoreHeader, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedScore)
            ? parsedScore
            : 0.0f;

        var gatewayLatencyMs = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Latency-Ms", out var latencyHeader) == true
            && double.TryParse(latencyHeader, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedLatency)
            ? parsedLatency
            : 0.0;

        var gatewayDecision = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Decision", out var decisionHeader) == true
            && Enum.TryParse<AntiBotDecision>(decisionHeader, true, out var parsedDecision)
            ? parsedDecision
            : AntiBotDecision.Allow;

        // Xác thực Challenge nếu request đi trực tiếp trong test chưa qua Gateway
        var isChallengeVerifiedByGateway = HttpContext?.Request.Headers.TryGetValue("X-AntiBot-Challenge-Verified", out var chVerified) == true
            && string.Equals(chVerified, "True", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(request.ChallengeToken) && !isChallengeVerifiedByGateway)
        {
            var error = cartVerifier == null ? "ChallengeVerificationUnavailable"
                : await cartVerifier.VerifyAsync(request.ChallengeToken, request.ChallengeProvider, ct);

            if (error != null)
            {
                var unavailable = error == "ChallengeVerificationUnavailable";
                if (unavailable)
                {
                    Response.Headers["Retry-After"] = Random.Shared.Next(2, 6).ToString();
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        code = error,
                        message = "Verification service unavailable. Please retry."
                    });
                }

                var failStatus = violationTracker != null
                    ? await violationTracker.RecordViolationAsync(request.SessionToken, request.ResolvedDeviceFingerprint, clientIp, 1, ct)
                    : new ViolationStatus { Score = 1, CooldownSeconds = 5, IsHardCutoff = false, RetryAfterSeconds = 5 };

                Response.Headers["Retry-After"] = Math.Max(1, failStatus.RetryAfterSeconds).ToString();
                return StatusCode(StatusCodes.Status403Forbidden,
                    new
                    {
                        code = error,
                        message = isCart ? "Could not verify this cart. Please retry checkout." : "Verification failed or expired. Please retry checkout.",
                        violationScore = failStatus.Score,
                        cooldownSeconds = failStatus.CooldownSeconds,
                        retryAfterSeconds = failStatus.RetryAfterSeconds,
                        isHardCutoff = failStatus.IsHardCutoff
                    });
            }

            logger.LogInformation(
                "Checkout Challenge token verified ({Provider}). Elevating decision to ALLOW for {Email}.",
                request.ChallengeProvider ?? "turnstile", request.BuyerEmail);
        }

        // Thu thập telemetry phục vụ log & cập nhật sliding window
        var telemetry = await telemetryService.MeasureAsync(
            request.SessionToken,
            request.BuyerEmail,
            request.ResolvedDeviceFingerprint,
            clientIp,
            ct);

        logger.LogInformation(
            "Checkout authorized by AntiBot Gateway: Decision={Decision}, RiskScore={Score}, GatewayLatency={Duration}ms",
            gatewayDecision, gatewayScore, gatewayLatencyMs);

        var now = _clock.GetUtcNow();

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var ids = lines.Select(line => line.TierId).ToArray();
                var tiers = await db.TicketTiers.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
                if (tiers.Count != lines.Count) return NotFound(new { message = "Ticket tier not found." });
                var firstTier = tiers[request.TierId];
                if (tiers.Values.Any(t => t.EventId != firstTier.EventId))
                    return BadRequest(new { message = "All cart items must belong to the same event." });

                var maxPerAccount = resaleOptions?.MaxTicketsPerAccountPerEvent > 0
                    ? resaleOptions.MaxTicketsPerAccountPerEvent
                    : 4;
                var requestedTotal = lines.Sum(l => l.Quantity);
                if (requestedTotal > maxPerAccount)
                {
                    return BadRequest(new
                    {
                        code = "TICKET_LIMIT_EXCEEDED",
                        message = $"Each account can purchase at most {maxPerAccount} tickets per event.",
                        maxAllowed = maxPerAccount,
                        requested = requestedTotal
                    });
                }

                if (!string.IsNullOrWhiteSpace(request.BuyerEmail))
                {
                    var normalizedEmail = request.BuyerEmail.Trim().ToLowerInvariant();
                    var alreadyPurchased = await db.MockOrders
                        .Where(o => o.EventId == firstTier.EventId
                                 && o.Status == "SUCCESS"
                                 && o.BuyerEmail != null
                                 && o.BuyerEmail.ToLower() == normalizedEmail)
                        .SumAsync(o => (int?)o.Quantity, ct) ?? 0;

                    if (alreadyPurchased + requestedTotal > maxPerAccount)
                    {
                        return Conflict(new
                        {
                            code = "TICKET_LIMIT_EXCEEDED",
                            message = $"Account ticket limit reached ({alreadyPurchased}/{maxPerAccount} tickets already purchased for this event).",
                            maxAllowed = maxPerAccount,
                            alreadyPurchased,
                            requested = requestedTotal
                        });
                    }
                }

                foreach (var line in lines)
                {
                    var available = tiers[line.TierId].AvailableQuantity;
                    if (available < line.Quantity)
                        return Conflict(new { message = "Not enough inventory.", available, requested = line.Quantity });
                }

                var issuedTickets = new List<MockTicket>();
                var orders = new List<MockOrder>();
                var orgId = Guid.TryParse(resaleOptions?.OrganizerId, out var parsed) ? parsed
                    : Guid.Parse("e0000000-0000-0000-0000-000000000001");
                var mappings = new List<(string Code, TicketMapping Mapping)>();
                foreach (var line in lines)
                {
                    var tier = tiers[line.TierId];
                    // 3. Trừ tồn kho nguyên tử
                    tier.AvailableQuantity -= line.Quantity;

                    // 4. Tạo đơn hàng (Mua vé sơ cấp không cần thanh toán -> SUCCESS)
                    var order = new MockOrder
                    {
                        Id          = Guid.NewGuid(),
                        TierId      = tier.Id,
                        EventId     = tier.EventId,
                        TierName    = tier.TierName,
                        Quantity    = line.Quantity,
                        UnitPrice   = tier.Price,
                        TotalAmount = tier.Price * line.Quantity,
                        Status      = "SUCCESS",
                        BuyerEmail  = request.BuyerEmail,
                    };
                    db.MockOrders.Add(order);
                    orders.Add(order);

                    // Lookup existing EventStartAt for this event (or default to +14d) so Event Date is never blank
                    var eventStartAt = await db.MockTickets.AsNoTracking()
                        .Where(t => t.EventStartAt != null && (
                            t.EventName == tier.EventId
                            || (tier.EventId == "atsh-2026" && t.EventName == "Anh Trai Say Hi Concert 2026")
                            || (tier.EventId == "mixtape-hanoi-2026" && t.EventName == "Mixtape Hanoi 2026")
                            || (tier.EventId == "westlife-2026" && t.EventName == "Westlife Vietnam Tour 2026")))
                        .Select(t => t.EventStartAt)
                        .FirstOrDefaultAsync(ct)
                        ?? now.AddDays(14);

                    // 5. Sinh MockTicket chính thức cho từng vé trong cùng Transaction nguyên tử
                    for (var i = 0; i < line.Quantity; i++)
                    {
                        var randHex = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                        var ticketCode = $"{GenerateTierPrefix(tier.TierName)}-{now:yyyy}-{randHex}";
                        var ticket = new MockTicket
                        {
                            Id            = Guid.NewGuid(),
                            OrganizerId   = orgId,
                            TicketCode    = ticketCode,
                            EventName     = tier.EventId,
                            EventStartAt  = eventStartAt,
                            SeatZone      = tier.TierName,
                            OriginalPrice = tier.Price,
                            OwnerEmail    = request.BuyerEmail?.Trim() ?? string.Empty,
                            OwnerName     = request.BuyerName?.Trim(),
                            OwnerPhone    = request.BuyerPhone?.Trim(),
                            Status        = "VALID",
                            CreatedAt     = now.UtcDateTime,
                            UpdatedAt     = now.UtcDateTime,
                        };
                        db.MockTickets.Add(ticket);
                        issuedTickets.Add(ticket);
                        if (resaleOptions != null)
                            mappings.Add((ticketCode, new TicketMapping { EventId = tier.EventId, TierId = tier.Id.ToString() }));
                    }
                }

                // 6. SaveChanges — EF kiểm tra xmin, ném DbUpdateConcurrencyException nếu race
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                if (resaleOptions != null)
                    foreach (var mapping in mappings)
                        resaleOptions.TicketMappings[mapping.Code] = mapping.Mapping;
                var firstOrder = orders[0];
                var totalQuantity = orders.Sum(o => o.Quantity);

                // Ghi nhận số vé đang giữ vào Redis sau khi commit thành công (BE-PIPE-8.2.3)
                if (slidingWindowService != null && !string.IsNullOrWhiteSpace(request.BuyerEmail))
                {
                    await slidingWindowService.RecordHoldAsync(request.BuyerEmail, totalQuantity, ct: ct);
                }

                return Ok(new
                {
                    orderId            = firstOrder.Id,
                    tierId             = firstOrder.TierId,
                    eventId            = firstOrder.EventId,
                    tierName           = firstOrder.TierName,
                    quantity           = totalQuantity,
                    unitPrice          = firstOrder.UnitPrice,
                    totalAmount        = orders.Sum(o => o.TotalAmount),
                    status             = firstOrder.Status,
                    remainingAvailable = firstTier.AvailableQuantity,
                    tickets            = issuedTickets.Select(t => new
                    {
                        ticketCode  = t.TicketCode,
                        seatZone    = t.SeatZone,
                        originalPrice = t.OriginalPrice,
                        ownerEmail  = t.OwnerEmail,
                        ownerName   = t.OwnerName,
                        ownerPhone  = t.OwnerPhone,
                        status      = t.Status,
                    }),
                    antiBot = new
                    {
                        decision        = gatewayDecision.ToString(),
                        riskScore       = gatewayScore,
                        isFailOpen      = false,
                        guardDurationMs = gatewayLatencyMs
                    },
                    telemetry          = new
                    {
                        timeToCheckoutSeconds = telemetry.TimeToCheckoutSeconds,
                        concurrentHoldCount   = telemetry.ConcurrentHoldCount,
                        burstRate10s          = telemetry.BurstRate10s,
                        deviceAccountOverlap  = telemetry.DeviceAccountOverlap,
                        executionDurationMs   = telemetry.ExecutionDurationMs,
                        redisDurationMs       = telemetry.RedisDurationMs,
                        isSessionValid        = telemetry.IsSessionValid
                    }
                });
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await tx.RollbackAsync(ct);
                logger.LogWarning(
                    "Checkout attempt {Attempt}/{Max} lost concurrency race for tier {TierId}. Retrying...",
                    attempt, MaxRetries, request.TierId);

                if (attempt == MaxRetries)
                {
                    logger.LogError(ex, "Checkout failed after {Max} retries for tier {TierId}.",
                        MaxRetries, request.TierId);
                    return StatusCode(503, new { message = "Server is busy, please retry." });
                }

                db.ChangeTracker.Clear();
                // Back-off nhỏ trước khi retry
                await Task.Delay(attempt * 50, ct);
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                logger.LogError(ex, "Unexpected error during checkout for tier {TierId}.", request.TierId);
                throw;
            }
        }

        return StatusCode(503, new { message = "Checkout failed unexpectedly." });
    }

    private static string GenerateTierPrefix(string tierName)
    {
        var lower = tierName.ToLowerInvariant();
        if (lower.Contains("vip") || lower.Contains("diamond")) return "ATSH-VIP";
        if (lower.Contains("ga") || lower.Contains("standing")) return "ATSH-GA";
        return "ATSH-STD";
    }
}

public record CheckoutLine(Guid TierId, int Quantity, string? SessionToken);

public class CheckoutRequest
{
    public Guid TierId { get; set; }
    public int Quantity { get; set; }
    public string? BuyerEmail { get; set; }
    public string? BuyerName { get; set; }
    public string? BuyerPhone { get; set; }
    public string? SessionToken { get; set; }
    public string? DeviceFingerprint { get; set; }
    public ClientTelemetryDto? Telemetry { get; set; }
    public List<CheckoutLine>? AdditionalItems { get; set; }
    public string? ChallengeToken { get; set; }
    public string? ChallengeProvider { get; set; }

    public string? ResolvedDeviceFingerprint =>
        !string.IsNullOrWhiteSpace(DeviceFingerprint)
            ? DeviceFingerprint
            : Telemetry?.DeviceFingerprint;
}
