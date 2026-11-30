using Microsoft.EntityFrameworkCore;
using MockOrganizer.API.Entities;

namespace MockOrganizer.API.Data;

public static class OrganizerDatabaseSeeder
{
    // Dọn dẹp logs và các vé phụ để lượt quét cổng luôn làm mới theo ngày hôm đó
    public static async Task CleanGateHistoryAsync(
        OrganizerDbContext context,
        IReadOnlySet<Guid> seedIds,
        bool resetOperationalData)
    {
        // Mỗi lần khởi động đều quay về bộ dữ liệu demo xác định: xóa lịch sử
        // quét và mọi vé phát sinh ngoài seed, rồi SeedOrganizerAsync nạp lại seed chuẩn.
        context.GateAccessLogs.RemoveRange(await context.GateAccessLogs.ToListAsync());

        var extraTickets = await context.MockTickets
            .Where(t => !seedIds.Contains(t.Id))
            .ToListAsync();
        if (extraTickets.Any())
        {
            context.MockTickets.RemoveRange(extraTickets);
        }
    }

    // keepExistingData = true is the startup "Keep" mode (Startup:DataMode=Keep, the default): rows
    // that already exist are neither deleted nor overwritten; only missing demo rows are added and the
    // demo event dates move to today. false is the "Reset" mode below (Startup:DataMode=Reset, reset-all).
    public static async Task SeedOrganizerAsync(
        OrganizerDbContext context,
        bool resetOperationalData = false,
        bool keepExistingData = false)
    {
        // 1. Auto-apply any pending migrations on startup (code-first auto-init)
        await context.Database.MigrateAsync();

        var now = DateTimeOffset.UtcNow;
        var vietnamNow = now.ToOffset(TimeSpan.FromHours(7));
        var atshEventStart = new DateTimeOffset(vietnamNow.Date.AddDays(1).AddHours(22), vietnamNow.Offset).ToUniversalTime();
        var spaceSpeakersEventStart = now.AddDays(45);
        var westlifeEventStart = now.AddDays(60);
        const decimal singleTicketPrice = 120_000m;
        const decimal comboFirstTicketPrice = 100_000m;
        const decimal comboSecondTicketPrice = 150_000m;

        // 2. Seed & Deterministic Reset of Mock Tickets
        // --- VieON ticket IDs ---
        var ticket1Id = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        var ticket2Id = Guid.Parse("a0000000-0000-0000-0000-000000000002");
        var ticket3Id = Guid.Parse("a0000000-0000-0000-0000-000000000003");
        var ticket4Id = Guid.Parse("a0000000-0000-0000-0000-000000000004");
        var ticket5Id = Guid.Parse("a0000000-0000-0000-0000-000000000005");
        // VieON Cặp 2 vé bán lẻ trên sàn
        var ticketPair1Id = Guid.Parse("a0000000-0000-0000-0000-00000000000c");
        var ticketPair2Id = Guid.Parse("a0000000-0000-0000-0000-00000000000d");
        // VieON combo demo quét cổng
        var gateComboTickets = new[]
        {
            (Id: Guid.Parse("a0000000-0000-0000-0000-00000000000e"), Code: "ATSH-GA-003", Seat: "GA Standing Zone 1 - No. 03", Price: comboFirstTicketPrice),
            (Id: Guid.Parse("a0000000-0000-0000-0000-00000000000f"), Code: "ATSH-GA-004", Seat: "GA Standing Zone 1 - No. 04", Price: comboSecondTicketPrice)
        };
        // --- SpaceSpeakers ticket IDs ---
        var ticket6Id  = Guid.Parse("a0000000-0000-0000-0000-000000000006");
        var ticket7Id  = Guid.Parse("a0000000-0000-0000-0000-000000000007");
        var ticket8Id  = Guid.Parse("a0000000-0000-0000-0000-000000000008");
        // --- Live Nation VN ticket IDs ---
        var ticket9Id  = Guid.Parse("a0000000-0000-0000-0000-000000000009");
        var ticket10Id = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
        var ticket11Id = Guid.Parse("a0000000-0000-0000-0000-00000000000b");

        var seedIds = new HashSet<Guid>
        {
            ticket1Id, ticket2Id, ticket3Id, ticket4Id, ticket5Id,  // VieON (Single + Combo 3)
            ticketPair1Id, ticketPair2Id,                            // VieON (Cặp 2 vé bán lẻ)
            gateComboTickets[0].Id, gateComboTickets[1].Id,          // VieON (combo demo quét cổng)
            ticket6Id, ticket7Id, ticket8Id,                         // SpaceSpeakers
            ticket9Id, ticket10Id, ticket11Id                        // Live Nation VN
        };

        // US-5.1 Multi-Tenant: 3 independent organizer IDs
        var vieOnId         = Guid.Parse("e0000000-0000-0000-0000-000000000001"); // VieON (matches Core API)
        var spaceSpeakersId = Guid.Parse("b0000000-0000-0000-0000-000000000002"); // SpaceSpeakers
        var liveNationVnId  = Guid.Parse("b0000000-0000-0000-0000-000000000003"); // Live Nation VN

        // Clean OTPs and leftover resale locks so cancelled tickets can request OTP again
        if (!keepExistingData)
        {
            context.MockOtps.RemoveRange(await context.MockOtps.ToListAsync());
            await context.Database.ExecuteSqlRawAsync("DELETE FROM organizer_resale_records");
            await CleanGateHistoryAsync(context, seedIds, resetOperationalData);
        }

        // =====================================================================
        // BTC 1: VieON — Anh Trai Say Hi Concert 2026
        // Các vé dùng trong kịch bản demo (VIP-888/887/886, GA-999, GA-003/004) không gắn ngày diễn để quét cổng
        // được ngày nào cũng được. GA-001/002 vẫn gắn ngày để demo trường hợp sai ngày.
        // =====================================================================
        var ticket1 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket1Id);
        if (ticket1 == null)
        {
            ticket1 = new MockTicket { Id = ticket1Id };
            await context.MockTickets.AddAsync(ticket1);
        }
        ticket1.OrganizerId = vieOnId;
        ticket1.TicketCode = "ATSH-VIP-888";
        ticket1.EventName = "Anh Trai Say Hi Concert 2026";
        ticket1.EventStartAt = null;
        ticket1.SeatZone = "VIP Zone A - Row 1 Seat 12";
        ticket1.OriginalPrice = singleTicketPrice;
        ticket1.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket1.OwnerPhone = "0901234567";
        ticket1.OwnerName = "Nguyen Van Seller";
        ticket1.Status = "VALID";

        var ticket2 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket2Id);
        if (ticket2 == null)
        {
            ticket2 = new MockTicket { Id = ticket2Id };
            await context.MockTickets.AddAsync(ticket2);
        }
        ticket2.OrganizerId = vieOnId;
        ticket2.TicketCode = "ATSH-GA-999";
        ticket2.EventName = "Anh Trai Say Hi Concert 2026";
        ticket2.EventStartAt = null;
        ticket2.SeatZone = "GA Standing Zone 2";
        ticket2.OriginalPrice = singleTicketPrice;
        ticket2.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket2.OwnerPhone = "0901234567";
        ticket2.OwnerName = "Nguyen Van Seller";
        ticket2.Status = "VALID";

        var ticket3 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket3Id);
        if (ticket3 == null)
        {
            ticket3 = new MockTicket { Id = ticket3Id };
            await context.MockTickets.AddAsync(ticket3);
        }
        ticket3.OrganizerId = vieOnId;
        ticket3.TicketCode = "ATSH-USED-001";
        ticket3.EventName = "Anh Trai Say Hi Concert 2026";
        ticket3.EventStartAt = atshEventStart;
        ticket3.SeatZone = "Standard Zone C";
        ticket3.OriginalPrice = singleTicketPrice;
        ticket3.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket3.OwnerPhone = "0901234567";
        ticket3.OwnerName = "Nguyen Van Seller";
        ticket3.Status = "USED";

        var ticket4 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket4Id);
        if (ticket4 == null)
        {
            ticket4 = new MockTicket { Id = ticket4Id };
            await context.MockTickets.AddAsync(ticket4);
        }
        ticket4.OrganizerId = vieOnId;
        ticket4.TicketCode = "ATSH-VIP-887";
        ticket4.EventName = "Anh Trai Say Hi Concert 2026";
        ticket4.EventStartAt = null;
        ticket4.SeatZone = "VIP Zone A - Row 2 Seat 08";
        ticket4.OriginalPrice = comboFirstTicketPrice;
        ticket4.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket4.OwnerPhone = "0901234567";
        ticket4.OwnerName = "Nguyen Van Seller";
        ticket4.Status = "VALID";

        var ticket5 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket5Id);
        if (ticket5 == null)
        {
            ticket5 = new MockTicket { Id = ticket5Id };
            await context.MockTickets.AddAsync(ticket5);
        }
        ticket5.OrganizerId = vieOnId;
        ticket5.TicketCode = "ATSH-VIP-886";
        ticket5.EventName = "Anh Trai Say Hi Concert 2026";
        ticket5.EventStartAt = null;
        ticket5.SeatZone = "VIP Zone A - Row 2 Seat 09";
        ticket5.OriginalPrice = comboSecondTicketPrice;
        ticket5.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket5.OwnerPhone = "0901234567";
        ticket5.OwnerName = "Nguyen Van Seller";
        ticket5.Status = "VALID";

        // VieON Cặp 2 vé bán lẻ trên sàn
        var ticketPair1 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticketPair1Id);
        if (ticketPair1 == null)
        {
            ticketPair1 = new MockTicket { Id = ticketPair1Id };
            await context.MockTickets.AddAsync(ticketPair1);
        }
        ticketPair1.OrganizerId = vieOnId;
        ticketPair1.TicketCode = "ATSH-GA-001";
        ticketPair1.EventName = "Anh Trai Say Hi Concert 2026";
        ticketPair1.EventStartAt = atshEventStart;
        ticketPair1.SeatZone = "GA Standing Zone 1 - No. 01";
        ticketPair1.OriginalPrice = comboFirstTicketPrice;
        ticketPair1.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticketPair1.OwnerPhone = "0901234567";
        ticketPair1.OwnerName = "Nguyen Van Seller";
        ticketPair1.Status = "VALID";

        var ticketPair2 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticketPair2Id);
        if (ticketPair2 == null)
        {
            ticketPair2 = new MockTicket { Id = ticketPair2Id };
            await context.MockTickets.AddAsync(ticketPair2);
        }
        ticketPair2.OrganizerId = vieOnId;
        ticketPair2.TicketCode = "ATSH-GA-002";
        ticketPair2.EventName = "Anh Trai Say Hi Concert 2026";
        ticketPair2.EventStartAt = atshEventStart;
        ticketPair2.SeatZone = "GA Standing Zone 1 - No. 02";
        ticketPair2.OriginalPrice = comboSecondTicketPrice;
        ticketPair2.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticketPair2.OwnerPhone = "0901234567";
        ticketPair2.OwnerName = "Nguyen Van Seller";
        ticketPair2.Status = "VALID";

        // Combo demo quét cổng: không gắn ngày diễn (EventStartAt = null) nên cổng không chặn sai ngày,
        // còn tin bán bên Core vẫn thuộc sự kiện ngày mai để không vướng hạn chót 2 giờ.
        foreach (var item in gateComboTickets)
        {
            var ticket = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == item.Id);
            if (ticket == null)
            {
                ticket = new MockTicket { Id = item.Id };
                await context.MockTickets.AddAsync(ticket);
            }
            ticket.OrganizerId = vieOnId;
            ticket.TicketCode = item.Code;
            ticket.EventName = "Anh Trai Say Hi Concert 2026";
            ticket.EventStartAt = null;
            ticket.SeatZone = item.Seat;
            ticket.OriginalPrice = item.Price;
            ticket.OwnerEmail = "linhtranlatao2004@gmail.com";
            ticket.OwnerPhone = "0901234567";
            ticket.OwnerName = "Nguyen Van Seller";
            ticket.Status = "VALID";
        }

        // =====================================================================
        // BTC 2: SpaceSpeakers — Mixtape Hanoi 2026
        // =====================================================================
        var ticket6 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket6Id);
        if (ticket6 == null)
        {
            ticket6 = new MockTicket { Id = ticket6Id };
            await context.MockTickets.AddAsync(ticket6);
        }
        ticket6.OrganizerId = spaceSpeakersId;
        ticket6.TicketCode = "SS-VIP-001";
        ticket6.EventName = "Mixtape Hanoi 2026";
        ticket6.EventStartAt = spaceSpeakersEventStart;
        ticket6.SeatZone = "VIP Lounge A";
        ticket6.OriginalPrice = 3500000;
        ticket6.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket6.OwnerPhone = "0901234567";
        ticket6.OwnerName = "Nguyen Van Seller";
        ticket6.Status = "VALID";

        var ticket7 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket7Id);
        if (ticket7 == null)
        {
            ticket7 = new MockTicket { Id = ticket7Id };
            await context.MockTickets.AddAsync(ticket7);
        }
        ticket7.OrganizerId = spaceSpeakersId;
        ticket7.TicketCode = "SS-GA-001";
        ticket7.EventName = "Mixtape Hanoi 2026";
        ticket7.EventStartAt = spaceSpeakersEventStart;
        ticket7.SeatZone = "GA Floor Zone";
        ticket7.OriginalPrice = 1200000;
        ticket7.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket7.OwnerPhone = "0901234567";
        ticket7.OwnerName = "Nguyen Van Seller";
        ticket7.Status = "VALID";

        var ticket8 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket8Id);
        if (ticket8 == null)
        {
            ticket8 = new MockTicket { Id = ticket8Id };
            await context.MockTickets.AddAsync(ticket8);
        }
        ticket8.OrganizerId = spaceSpeakersId;
        ticket8.TicketCode = "SS-USED-001";
        ticket8.EventName = "Mixtape Hanoi 2026";
        ticket8.EventStartAt = spaceSpeakersEventStart;
        ticket8.SeatZone = "Standard Zone";
        ticket8.OriginalPrice = 800000;
        ticket8.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket8.OwnerPhone = "0901234567";
        ticket8.OwnerName = "Nguyen Van Seller";
        ticket8.Status = "USED";

        // =====================================================================
        // BTC 3: Live Nation VN — Westlife Vietnam Tour 2026
        // =====================================================================
        var ticket9 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket9Id);
        if (ticket9 == null)
        {
            ticket9 = new MockTicket { Id = ticket9Id };
            await context.MockTickets.AddAsync(ticket9);
        }
        ticket9.OrganizerId = liveNationVnId;
        ticket9.TicketCode = "LN-VIP-001";
        ticket9.EventName = "Westlife Vietnam Tour 2026";
        ticket9.EventStartAt = westlifeEventStart;
        ticket9.SeatZone = "VIP Platinum";
        ticket9.OriginalPrice = 5000000;
        ticket9.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket9.OwnerPhone = "0901234567";
        ticket9.OwnerName = "Nguyen Van Seller";
        ticket9.Status = "VALID";

        var ticket10 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket10Id);
        if (ticket10 == null)
        {
            ticket10 = new MockTicket { Id = ticket10Id };
            await context.MockTickets.AddAsync(ticket10);
        }
        ticket10.OrganizerId = liveNationVnId;
        ticket10.TicketCode = "LN-GA-001";
        ticket10.EventName = "Westlife Vietnam Tour 2026";
        ticket10.EventStartAt = westlifeEventStart;
        ticket10.SeatZone = "GA Standing";
        ticket10.OriginalPrice = 1500000;
        ticket10.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket10.OwnerPhone = "0901234567";
        ticket10.OwnerName = "Nguyen Van Seller";
        ticket10.Status = "VALID";

        var ticket11 = await context.MockTickets.FirstOrDefaultAsync(t => t.Id == ticket11Id);
        if (ticket11 == null)
        {
            ticket11 = new MockTicket { Id = ticket11Id };
            await context.MockTickets.AddAsync(ticket11);
        }
        ticket11.OrganizerId = liveNationVnId;
        ticket11.TicketCode = "LN-CANCEL-001";
        ticket11.EventName = "Westlife Vietnam Tour 2026";
        ticket11.EventStartAt = westlifeEventStart;
        ticket11.SeatZone = "Standard Zone";
        ticket11.OriginalPrice = 900000;
        ticket11.OwnerEmail = "linhtranlatao2004@gmail.com";
        ticket11.OwnerPhone = "0901234567";
        ticket11.OwnerName = "Nguyen Van Seller";
        ticket11.Status = "CANCELLED";

        await SeedTicketTiersAsync(context);
        await SaveSeedAsync(context, keepExistingData);
    }

    // The seed blocks write every demo field. In Keep mode, undo those writes (and any delete) on
    // rows that already existed, except the demo event date, so owners, statuses and stock stay
    // as they were. Rows added because they were missing are saved as usual.
    private static Task SaveSeedAsync(OrganizerDbContext context, bool keepExistingData)
    {
        if (keepExistingData)
        {
            foreach (var entry in context.ChangeTracker.Entries().ToList())
            {
                if (entry.State == EntityState.Deleted)
                {
                    entry.State = EntityState.Unchanged;
                    continue;
                }

                if (entry.State != EntityState.Modified) continue;
                foreach (var property in entry.Properties.Where(p => p.IsModified).ToList())
                {
                    if (entry.Entity is MockTicket && property.Metadata.Name == nameof(MockTicket.EventStartAt)) continue;
                    property.CurrentValue = property.OriginalValue;
                    property.IsModified = false;
                }
            }
        }

        return context.SaveChangesAsync();
    }

    private static async Task SeedTicketTiersAsync(OrganizerDbContext context)
    {
        // Deterministic Guid prefix: c0000000-... (chỉ Add nếu chưa tồn tại)
        var tiers = new[]
        {
            // ── VieON: Anh Trai Say Hi Concert 2026 ──────────────────────
            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000001"),
                  EventId = "atsh-2026",
                  TierName = "VIP Zone A", Price = 120_000m,
                  Total = 100, Available = 47 },

            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000002"),
                  EventId = "atsh-2026",
                  TierName = "GA Standing", Price = 120_000m,
                  Total = 500, Available = 312 },

            // ── SpaceSpeakers: Mixtape Hanoi 2026 ────────────────────────
            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000003"),
                  EventId = "mixtape-hanoi-2026",
                  TierName = "VIP Lounge A", Price = 3_500_000m,
                  Total = 80, Available = 30 },

            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000004"),
                  EventId = "mixtape-hanoi-2026",
                  TierName = "GA Floor Zone", Price = 800_000m,
                  Total = 400, Available = 250 },

            // ── Live Nation VN: Westlife Vietnam Tour 2026 ───────────────
            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000005"),
                  EventId = "westlife-vn-2026",
                  TierName = "VIP Platinum", Price = 5_000_000m,
                  Total = 60, Available = 18 },

            new { Id = Guid.Parse("c0000000-0000-0000-0000-000000000006"),
                  EventId = "westlife-vn-2026",
                  TierName = "GA Standing", Price = 1_500_000m,
                  Total = 300, Available = 189 },
        };

        foreach (var t in tiers)
        {
            var existing = await context.TicketTiers.FirstOrDefaultAsync(x => x.Id == t.Id);
            if (existing == null)
            {
                await context.TicketTiers.AddAsync(new TicketTier
                {
                    Id                = t.Id,
                    EventId           = t.EventId,
                    TierName          = t.TierName,
                    Price             = t.Price,
                    TotalQuantity     = t.Total,
                    AvailableQuantity = t.Available,
                });
            }
            else
            {
                existing.Price             = t.Price;
                existing.TotalQuantity     = t.Total;
                existing.AvailableQuantity = t.Available;
            }
        }
    }
}
