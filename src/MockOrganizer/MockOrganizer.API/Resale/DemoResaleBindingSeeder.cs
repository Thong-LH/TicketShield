using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using TicketShield.Contracts.Organizer.V1;

namespace MockOrganizer.API.Resale;

/// <summary>
/// Creates genuine durable Organizer verification/lock records for the
/// deterministic marketplace demo listings. This keeps seeded tickets on the
/// same transfer path as tickets published through OTP verification.
/// </summary>
public static class DemoResaleBindingSeeder
{
    public sealed record Binding(string TicketCode, Guid VerificationId, Guid LockId);

    public static readonly Binding[] Bindings =
    [
        new("ATSH-GA-999", Guid.Parse("d1000000-0000-0000-0000-000000000001"), Guid.Parse("d2000000-0000-0000-0000-000000000001")),
        new("ATSH-GA-001", Guid.Parse("d1000000-0000-0000-0000-000000000002"), Guid.Parse("d2000000-0000-0000-0000-000000000002")),
        new("ATSH-GA-002", Guid.Parse("d1000000-0000-0000-0000-000000000003"), Guid.Parse("d2000000-0000-0000-0000-000000000003")),
        new("ATSH-GA-003", Guid.Parse("d1000000-0000-0000-0000-000000000004"), Guid.Parse("d2000000-0000-0000-0000-000000000004")),
        new("ATSH-GA-004", Guid.Parse("d1000000-0000-0000-0000-000000000005"), Guid.Parse("d2000000-0000-0000-0000-000000000005"))
    ];

    public static async Task SeedAsync(ResaleStore store, ResaleOptions options, CancellationToken ct = default)
    {
        const string caller = "ticketshield-core";
        var requester = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D");
        var now = DateTimeOffset.UtcNow;

        foreach (var binding in Bindings)
        {
            var sessionKey = $"session:{binding.VerificationId:D}";
            if (await store.Read<SessionState>(sessionKey, ct) is not null)
                continue;

            var ticket = await store.Tickets.SingleOrDefaultAsync(t => t.TicketCode == binding.TicketCode, ct);
            if (ticket is null || !string.Equals(ticket.Status, "VALID", StringComparison.OrdinalIgnoreCase))
                continue;

            var ownerRevision = Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(options.HmacKey),
                Encoding.UTF8.GetBytes($"{ticket.Id}|{ticket.OwnerEmail}|{ticket.OwnerPhone}|{ticket.OwnerName}")));
            var currentKeyHash = Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(options.HmacKey),
                Encoding.UTF8.GetBytes(binding.TicketCode)));
            var ticketRevision = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{ticket.Id}|{now:O}|LOCKED_FOR_RESALE")));
            var operationId = Guid.NewGuid().ToString("D");
            var receipt = new VerificationReceipt
            {
                ReceiptId = Guid.NewGuid().ToString("D"),
                Operation = new OperationContext
                {
                    OperationId = operationId,
                    VerificationId = binding.VerificationId.ToString("D"),
                    RequesterRef = requester
                },
                Ticket = new TicketSnapshot
                {
                    Ticket = new TicketReference
                    {
                        OrganizerId = ticket.OrganizerId.ToString("D"),
                        TicketCode = binding.TicketCode
                    },
                    TicketId = ticket.Id.ToString("D"),
                    OwnerRevision = ownerRevision,
                    TicketRevision = ticketRevision,
                    OriginalPrice = decimal.ToInt64(ticket.OriginalPrice),
                    EventName = ticket.EventName,
                    SeatZone = ticket.SeatZone
                },
                ResaleLock = new LockReference
                {
                    LockId = binding.LockId.ToString("D"),
                    Generation = 1
                },
                VerifiedAt = Timestamp.FromDateTimeOffset(now)
            };

            var session = new SessionState
            {
                Id = binding.VerificationId.ToString("D"),
                Caller = caller,
                Requester = requester,
                TicketCode = binding.TicketCode,
                OwnerRevision = ownerRevision,
                ReceiptJson = JsonFormatter.Default.Format(receipt),
                LockId = binding.LockId.ToString("D")
            };
            var resaleLock = new LockRecord
            {
                Id = binding.LockId.ToString("D"),
                SessionId = session.Id,
                Caller = caller,
                Requester = requester,
                TicketCode = binding.TicketCode,
                OrganizerId = ticket.OrganizerId.ToString("D"),
                OwnerRevision = ownerRevision,
                Generation = 1,
                AcquiredAt = now
            };

            ticket.Status = "LOCKED_FOR_RESALE";
            ticket.UpdatedAt = now;
            await store.Put(sessionKey, session, ct);
            await store.Put($"lock:{binding.LockId:D}", resaleLock, ct);
            await store.Put($"current:{currentKeyHash}", resaleLock, ct);
        }

        await store.SaveChangesAsync(ct);
    }
}
