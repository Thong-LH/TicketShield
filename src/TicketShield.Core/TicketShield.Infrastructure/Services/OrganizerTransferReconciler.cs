using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Organizer.V1;

namespace TicketShield.Infrastructure.Services;

/// <summary>The organizer operation id of one ticket transfer. The same inputs always give the same id.</summary>
public static class TransferOperationIds
{
    /// <summary>Current form: one id per order, so a fenced order never blocks the next purchase.</summary>
    public static string ForOrder(Guid listingId, Guid buyerId, Guid escrowId) =>
        Deterministic($"ticketshield-transfer:{listingId:D}:{buyerId:D}:{escrowId:D}");

    /// <summary>Form used before BR-E08, still asked about for orders that entered review before the upgrade.</summary>
    public static string Legacy(Guid listingId, Guid buyerId) =>
        Deterministic($"ticketshield-transfer:{listingId:D}:{buyerId:D}");

    private static string Deterministic(string seed)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        Span<byte> guidBytes = stackalloc byte[16];
        bytes.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes).ToString("D");
    }
}

public sealed class OrganizerTransferReconciler : IOrganizerTransferReconciler
{
    private readonly ITicketShieldDbContext _db;
    private readonly IOrganizerGateway _gateway;

    public OrganizerTransferReconciler(ITicketShieldDbContext db, IOrganizerGateway gateway)
    {
        _db = db;
        _gateway = gateway;
    }

    public async Task<OrganizerTransferCheck> CheckAsync(
        Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct)
    {
        var binding = await BindingAsync(listingId, ct);
        if (binding is null)
        {
            // TransferOwnershipByListingId never calls the organizer for such a listing.
            return new OrganizerTransferCheck(OrganizerTransferState.NotTransferred,
                Error: "The listing has no organizer lock, so nothing could have been transferred.");
        }

        try
        {
            foreach (var operation in Operations(binding, listingId, buyerId, escrowId, includeLegacyOperation))
            {
                var view = await _gateway.TransferStatus(new GetTransferStatusRequest { Transfer = operation }, ct);
                switch (view.Status)
                {
                    case TransferStatus.Transferred:
                        var code = view.Transfer?.NewTicket?.Ticket?.TicketCode;
                        return string.IsNullOrWhiteSpace(code)
                            ? new OrganizerTransferCheck(OrganizerTransferState.Unknown,
                                Error: "The organizer says the ticket moved but sent no new ticket code.")
                            : new OrganizerTransferCheck(OrganizerTransferState.Transferred, code, code);
                    case TransferStatus.NotTransferred:
                    case TransferStatus.Revoked:
                        continue;
                    default:
                        return new OrganizerTransferCheck(OrganizerTransferState.Unknown,
                            Error: $"The organizer gave no clear answer ({view.Status}).");
                }
            }

            return new OrganizerTransferCheck(OrganizerTransferState.NotTransferred);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new OrganizerTransferCheck(OrganizerTransferState.Unknown, Error: Describe(ex));
        }
    }

    public async Task<OrganizerRevokeResult> RevokeAsync(
        Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct)
    {
        var binding = await BindingAsync(listingId, ct);
        if (binding is null)
        {
            return new OrganizerRevokeResult(OrganizerRevokeState.Done);
        }

        try
        {
            foreach (var operation in Operations(binding, listingId, buyerId, escrowId, includeLegacyOperation))
            {
                var response = await _gateway.RevokeTransfer(new RevokeTransferRequest
                {
                    Transfer = operation,
                    LockId = binding.LockId
                }, ct);
                if (response.Outcome is not (RevokeOutcome.Revoked or RevokeOutcome.AlreadyRevoked or RevokeOutcome.NothingTransferred))
                {
                    return new OrganizerRevokeResult(OrganizerRevokeState.Unknown,
                        $"The organizer gave no clear answer to the revoke ({response.Outcome}).");
                }
            }

            return new OrganizerRevokeResult(OrganizerRevokeState.Done);
        }
        catch (RpcException ex) when (ex.Status.Detail == "TICKET_ALREADY_USED")
        {
            return new OrganizerRevokeResult(OrganizerRevokeState.Impossible,
                "The buyer's ticket was already used at the gate, so the organizer cannot revoke it.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new OrganizerRevokeResult(OrganizerRevokeState.Unknown, Describe(ex));
        }
    }

    private sealed record Binding(string VerificationId, string LockId, string Seller);

    private async Task<Binding?> BindingAsync(Guid listingId, CancellationToken ct)
    {
        var row = await _db.ResaleListings
            .AsNoTracking()
            .Where(l => l.Id == listingId)
            .Select(l => new { l.SellerId, l.OrganizerVerificationId, l.OrganizerLockId })
            .SingleOrDefaultAsync(ct);
        return row is null || string.IsNullOrWhiteSpace(row.OrganizerVerificationId) || string.IsNullOrWhiteSpace(row.OrganizerLockId)
            ? null
            : new Binding(row.OrganizerVerificationId, row.OrganizerLockId, row.SellerId.ToString("D"));
    }

    private static IEnumerable<OperationContext> Operations(
        Binding binding, Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation)
    {
        yield return Operation(binding, TransferOperationIds.ForOrder(listingId, buyerId, escrowId));
        if (includeLegacyOperation)
        {
            yield return Operation(binding, TransferOperationIds.Legacy(listingId, buyerId));
        }
    }

    private static OperationContext Operation(Binding binding, string operationId) => new()
    {
        OperationId = operationId,
        VerificationId = binding.VerificationId,
        RequesterRef = binding.Seller
    };

    private static string Describe(Exception ex) => ex is RpcException rpc
        ? $"Organizer error {rpc.StatusCode}: {rpc.Status.Detail}"
        : $"Could not reach the organizer ({ex.GetType().Name}).";
}
