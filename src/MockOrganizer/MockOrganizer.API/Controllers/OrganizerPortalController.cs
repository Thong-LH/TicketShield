using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MockOrganizer.API.Data;
using MockOrganizer.API.Entities;
using MockOrganizer.API.Models;
using MockOrganizer.API.Resale;
using System.Security.Cryptography;
using System.Text;

namespace MockOrganizer.API.Controllers;

[ApiController]
[Route("api/organizer")]
public class OrganizerPortalController(
    OrganizerDbContext db,
    ResaleStore resaleStore,
    ResaleOptions options) : ControllerBase
{
    private string Hash(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.HmacKey), Encoding.UTF8.GetBytes(value)));

    public sealed class CancelEventRequest
    {
        public string? Reason { get; set; }
    }

    /// <summary>
    /// BR-L06: the organizer cancels an event (by its event id, e.g. "concert-2026"). TicketShield is told at
    /// once so it can refund the resale buyers. Needs the organizer API key (X-Organizer-ApiKey), so a
    /// visitor of the demo portal cannot cancel events.
    /// </summary>
    [HttpPost("events/{eventId}/cancel")]
    public async Task<IActionResult> CancelEvent(
        [FromRoute] string eventId,
        [FromBody] CancelEventRequest? request,
        [FromServices] MockOrganizer.API.Gate.IEventCancelledNotifier notifier,
        [FromServices] IConfiguration configuration)
    {
        var apiKey = configuration["OrganizerResale:ApiKey"];
        var provided = Request.Headers["X-Organizer-ApiKey"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(provided) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(apiKey), Encoding.UTF8.GetBytes(provided)))
        {
            return Unauthorized(new { message = "Organizer API key required." });
        }

        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "The organizer cancelled the event." : request!.Reason!.Trim();
        using var response = await notifier.NotifyAsync(eventId.Trim(), reason, HttpContext.RequestAborted);
        var body = await response.Content.ReadAsStringAsync(HttpContext.RequestAborted);
        return new ContentResult { StatusCode = (int)response.StatusCode, Content = body, ContentType = "application/json" };
    }

    [HttpGet("tickets")]
    public async Task<IActionResult> GetTickets([FromQuery] string? search, [FromQuery] string? status)
    {
        var query = db.MockTickets.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLowerInvariant();
            query = query.Where(t => t.TicketCode.ToLower().Contains(s) || t.EventName.ToLower().Contains(s) || t.OwnerEmail.ToLower().Contains(s));
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(t => t.Status == status);
        }

        var list = await query.OrderByDescending(t => t.CreatedAt).Take(50).ToListAsync();
        return Ok(list);
    }

    [HttpPost("tickets/generate")]
    public async Task<IActionResult> GenerateTicket([FromBody] GenerateTicketRequest? request)
    {
        var quantity = request?.Quantity is > 0 ? request.Quantity : 1;
        if (quantity > 10)
        {
            return BadRequest(new { message = "Quantity must be between 1 and 10." });
        }

        if (request is { OriginalPrice: < 0 })
        {
            return BadRequest(new { message = "Original price must be positive." });
        }

        var now = DateTimeOffset.UtcNow;
        var eventName = string.IsNullOrWhiteSpace(request?.EventName) ? "Anh Trai Say Hi Concert 2026" : request.EventName.Trim();
        var eventStartAt = request?.EventStartAt ?? now.AddDays(14);
        var organizerId = request?.OrganizerId ?? Guid.Parse("e0000000-0000-0000-0000-000000000001");
        var ownerEmail = string.IsNullOrWhiteSpace(request?.OwnerEmail) ? "linhtranlatao2004@gmail.com" : request.OwnerEmail.Trim();
        var ownerPhone = string.IsNullOrWhiteSpace(request?.OwnerPhone) ? "0901234567" : request.OwnerPhone.Trim();
        var ownerName = string.IsNullOrWhiteSpace(request?.OwnerName) ? "Nguyen Van Seller" : request.OwnerName.Trim();
        var zones = new[] { "VIP Zone A - Row 1 Seat 12", "VIP Zone B - Row 3 Seat 05", "GA Standing Zone 1", "Standard Zone C" };
        var requestedBaseCode = request?.TicketCode?.Trim().ToUpperInvariant();
        var created = new List<MockTicket>(quantity);

        for (var i = 0; i < quantity; i++)
        {
            var randSuffix = RandomNumberGenerator.GetInt32(1000, 9999).ToString();
            var seatZone = string.IsNullOrWhiteSpace(request?.SeatZone)
                ? zones[RandomNumberGenerator.GetInt32(zones.Length)]
                : request.SeatZone.Trim();

            string code;
            if (!string.IsNullOrEmpty(requestedBaseCode))
            {
                code = quantity == 1 ? requestedBaseCode : $"{requestedBaseCode}-{i + 1:D2}";
            }
            else
            {
                var tierPrefix = seatZone.Contains("VIP", StringComparison.OrdinalIgnoreCase) ? "VIP" : "GA";
                code = $"ATSH-{tierPrefix}-{randSuffix}{(quantity > 1 ? $"-{i + 1:D2}" : string.Empty)}";
            }

            if (await db.MockTickets.AnyAsync(t => t.TicketCode == code) || created.Any(t => t.TicketCode == code))
            {
                return Conflict(new { message = $"Ticket code {code} already exists." });
            }

            var price = request?.OriginalPrice > 0
                ? request.OriginalPrice
                : (code.Contains("VIP", StringComparison.OrdinalIgnoreCase) ? 2500000 : 1200000);

            var ticket = new MockTicket
            {
                Id = Guid.NewGuid(),
                OrganizerId = organizerId,
                TicketCode = code,
                EventName = eventName,
                EventStartAt = eventStartAt,
                SeatZone = seatZone,
                OriginalPrice = price,
                OwnerEmail = ownerEmail,
                OwnerPhone = ownerPhone,
                OwnerName = ownerName,
                Status = "VALID",
                CreatedAt = now,
                UpdatedAt = now
            };

            db.MockTickets.Add(ticket);
            created.Add(ticket);
        }

        await db.SaveChangesAsync();

        foreach (var ticket in created)
        {
            options.TicketMappings[ticket.TicketCode] = new TicketMapping
            {
                EventId = !string.IsNullOrWhiteSpace(request?.EventId) ? request.EventId.Trim() : "concert-2026",
                TierId = !string.IsNullOrWhiteSpace(request?.TierId)
                    ? request.TierId.Trim()
                    : (ticket.SeatZone.Contains("VIP", StringComparison.OrdinalIgnoreCase) ? "vip-zone-a" : "ga-zone")
            };
        }

        return quantity == 1
            ? Ok(created[0])
            : Ok(new { count = created.Count, tickets = created });
    }

    [HttpGet("tickets/{code}/inspect")]
    public async Task<IActionResult> InspectTicket([FromRoute] string code)
    {
        var normalizedCode = code?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCode))
        {
            return BadRequest(new { message = "Ticket code is required." });
        }

        var current = await db.MockTickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TicketCode == normalizedCode);
        if (current is null)
        {
            return NotFound(new { message = $"Ticket {normalizedCode} not found." });
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.TicketCode };
        var ancestors = new List<MockTicket>();
        var cursor = current;

        for (var depth = 0; depth < 20; depth++)
        {
            var prevCode = cursor.PreviousTicketCode;
            if (string.IsNullOrWhiteSpace(prevCode))
            {
                var trIdx = cursor.TicketCode.LastIndexOf("-TR-", StringComparison.OrdinalIgnoreCase);
                if (trIdx > 0)
                {
                    prevCode = cursor.TicketCode[..trIdx];
                }
            }

            if (string.IsNullOrWhiteSpace(prevCode) || !visited.Add(prevCode))
            {
                break;
            }

            var parent = await db.MockTickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TicketCode == prevCode);
            if (parent is null)
            {
                break;
            }

            ancestors.Add(parent);
            cursor = parent;
        }

        ancestors.Reverse();

        var descendants = new List<MockTicket>();
        cursor = current;
        for (var depth = 0; depth < 20; depth++)
        {
            var nextPrefix = cursor.TicketCode + "-TR-";
            var child = await db.MockTickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.PreviousTicketCode == cursor.TicketCode
                                       || t.TicketCode.StartsWith(nextPrefix));
            if (child is null || !visited.Add(child.TicketCode))
            {
                break;
            }

            descendants.Add(child);
            cursor = child;
        }

        var fullChain = new List<MockTicket>(ancestors.Count + 1 + descendants.Count);
        fullChain.AddRange(ancestors);
        fullChain.Add(current);
        fullChain.AddRange(descendants);

        var ownershipChain = fullChain.Select((node, idx) => new TicketOwnershipNode(
            Generation: $"F{idx}",
            TicketCode: node.TicketCode,
            OwnerName: node.OwnerName ?? string.Empty,
            OwnerEmail: node.OwnerEmail,
            OwnerPhone: node.OwnerPhone,
            Status: node.Status,
            CreatedAt: node.CreatedAt,
            TransferredAt: node.TransferredAt ?? (idx > 0 ? node.CreatedAt : null),
            IsCurrent: string.Equals(node.TicketCode, current.TicketCode, StringComparison.OrdinalIgnoreCase)
        )).ToList();

        var root = fullChain[0];
        var rootEmailLower = root.OwnerEmail.Trim().ToLowerInvariant();
        var primaryOrderEntity = await db.MockOrders.AsNoTracking()
            .Where(o => o.Status == "SUCCESS"
                     && o.BuyerEmail != null
                     && o.BuyerEmail.ToLower() == rootEmailLower)
            .OrderByDescending(o => o.TierName == root.SeatZone)
            .ThenByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync();

        var primaryOrder = primaryOrderEntity is null
            ? null
            : new PrimaryOrderSummary(
                OrderId: primaryOrderEntity.Id,
                EventId: primaryOrderEntity.EventId,
                TierName: primaryOrderEntity.TierName,
                Quantity: primaryOrderEntity.Quantity,
                TotalAmount: primaryOrderEntity.TotalAmount,
                Status: primaryOrderEntity.Status,
                PaidAt: primaryOrderEntity.CreatedAt);

        var lockHistory = new List<TicketLockHistoryItem>();
        foreach (var node in fullChain)
        {
            if (string.IsNullOrWhiteSpace(options.HmacKey))
            {
                continue;
            }

            var lockRecord = await resaleStore.Read<LockRecord>("current:" + Hash(node.TicketCode), HttpContext.RequestAborted);
            if (lockRecord is not null)
            {
                lockHistory.Add(new TicketLockHistoryItem(
                    TicketCode: node.TicketCode,
                    LockId: lockRecord.Id,
                    State: lockRecord.ReleasedAt.HasValue ? "Released" : "Held",
                    AcquiredAt: lockRecord.AcquiredAt,
                    ReleasedAt: lockRecord.ReleasedAt));
            }
        }

        var chainCodes = fullChain.Select(t => t.TicketCode).ToList();
        var gateLogs = (await db.GateAccessLogs.AsNoTracking()
                .Where(l => chainCodes.Contains(l.TicketCode))
                .ToListAsync())
            .OrderByDescending(l => l.ScannedAt)
            .Select(l => new TicketGateScanItem(
                Id: l.Id,
                TicketCode: l.TicketCode,
                GateName: l.GateName,
                Result: l.ScanResult,
                ScannedAt: l.ScannedAt))
            .ToList();

        var summary = new TicketInspectSummary(
            Id: current.Id,
            OrganizerId: current.OrganizerId,
            TicketCode: current.TicketCode,
            EventName: current.EventName,
            EventStartAt: current.EventStartAt,
            SeatZone: current.SeatZone,
            OriginalPrice: current.OriginalPrice,
            OwnerName: current.OwnerName ?? string.Empty,
            OwnerEmail: current.OwnerEmail,
            OwnerPhone: current.OwnerPhone,
            Status: current.Status,
            PreviousTicketCode: current.PreviousTicketCode,
            TransferredAt: current.TransferredAt,
            CreatedAt: current.CreatedAt,
            UpdatedAt: current.UpdatedAt);

        return Ok(new TicketInspectResponse(
            Ticket: summary,
            OwnershipChain: ownershipChain,
            PrimaryOrder: primaryOrder,
            LockHistory: lockHistory,
            GateAccessLogs: gateLogs));
    }

    [HttpPost("tickets/{code}/reset")]
    public async Task<IActionResult> ResetTicketStatus([FromRoute] string code)
    {
        var ticket = await db.MockTickets.FirstOrDefaultAsync(t => t.TicketCode == code);
        if (ticket == null) return NotFound(new { message = "Ticket not found." });

        var now = DateTimeOffset.UtcNow;
        var updated = await db.MockTickets
            .Where(row => row.Id == ticket.Id && row.Status != "REVOKED")
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, "VALID")
                .SetProperty(row => row.UpdatedAt, now), HttpContext.RequestAborted);
        if (updated == 0) return Conflict(new { message = "A revoked ticket cannot be reactivated." });
        ticket.Status = "VALID";
        ticket.UpdatedAt = now;

        // Also release any lock in resale store
        var lockKey = "current:" + Hash(code);
        var currentLock = await resaleStore.Read<LockRecord>(lockKey, HttpContext.RequestAborted);
        if (currentLock != null)
        {
            currentLock.ReleasedAt = DateTimeOffset.UtcNow;
            await resaleStore.Put(lockKey, currentLock, HttpContext.RequestAborted);
            await resaleStore.SaveChangesAsync();
        }

        return Ok(ticket);
    }

    [HttpGet("otps")]
    public async Task<IActionResult> GetLatestOtps([FromQuery] int limit = 15)
    {
        var otps = await db.MockOtps
            .AsNoTracking()
            .OrderByDescending(o => o.CreatedAt)
            .Take(limit)
            .ToListAsync();
        return Ok(otps);
    }

    [HttpGet("logs")]
    public async Task<IActionResult> GetLogs([FromQuery] int limit = 20)
    {
        var logs = await db.GateAccessLogs
            .AsNoTracking()
            .OrderByDescending(l => l.ScannedAt)
            .Take(limit)
            .ToListAsync();
        return Ok(logs);
    }

    [HttpPost("reset-all")]
    public async Task<IActionResult> ResetAllData()
    {
        await OrganizerDatabaseSeeder.SeedOrganizerAsync(db, resetOperationalData: true);
        return Ok(new { message = "Mock organizer database reset to seed data successfully." });
    }
}

public class GenerateTicketRequest
{
    public string? TicketCode { get; set; }
    public string? EventName { get; set; }
    public DateTimeOffset? EventStartAt { get; set; }
    public string? SeatZone { get; set; }
    public decimal OriginalPrice { get; set; }
    public string? OwnerEmail { get; set; }
    public string? OwnerPhone { get; set; }
    public string? OwnerName { get; set; }
    public Guid? OrganizerId { get; set; }
    public string? EventId { get; set; }
    public string? TierId { get; set; }
    public int Quantity { get; set; } = 1;
}
