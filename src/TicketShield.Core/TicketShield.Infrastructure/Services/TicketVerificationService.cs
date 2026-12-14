using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Application.Resale;
using TicketShield.Contracts;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Persistence.Resale;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

/// <summary>
/// Triển khai dịch vụ xác thực vé qua gRPC và quản lý tin bán lại (Ticket Verification & Lock Saga).
/// </summary>
public class TicketVerificationService : ITicketVerificationService
{
    private readonly TicketShieldDbContext _db;
    private readonly IOrganizerGateway _gateway;
    private readonly OrganizerConnectionOptions _options;
    private readonly TimeProvider _clock;
    private readonly ISystemSettingRepository _settingRepository;
    private readonly IEscrowBufferSettings? _bufferSettings;
    private readonly bool _allowDevelopmentProfileSync;
    private readonly ILogger<TicketVerificationService> _logger;

    public TicketVerificationService(
        TicketShieldDbContext db,
        IOrganizerGateway gateway,
        OrganizerConnectionOptions options,
        TimeProvider clock,
        ISystemSettingRepository settingRepository,
        IHostEnvironment hostEnvironment,
        IEscrowBufferSettings? bufferSettings = null,
        ILogger<TicketVerificationService>? logger = null)
    {
        _db = db;
        _gateway = gateway;
        _options = options;
        _clock = clock;
        _settingRepository = settingRepository;
        _bufferSettings = bufferSettings;
        _allowDevelopmentProfileSync = hostEnvironment.IsDevelopment();
        _logger = logger ?? NullLogger<TicketVerificationService>.Instance;
    }

    private static readonly EscrowStatus[] OpenPurchaseEscrowStatuses =
    {
        EscrowStatus.Locked,
        EscrowStatus.Releasing,
        EscrowStatus.Disputed,
        EscrowStatus.RefundQueued,
        EscrowStatus.TransferNeedsReview,
    };

    /// <summary>
    /// Blocks reselling a purchased ticket while its purchase escrow is still in the settlement window
    /// (not yet Released / paid out to the original seller).
    /// </summary>
    private async Task EnsureNotInPurchaseEscrowAsync(string? ticketCode, CancellationToken ct)
    {
        var normalized = ticketCode?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        var openEscrowCodes = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => OpenPurchaseEscrowStatuses.Contains(e.Status)
                     && e.NewTicketCode != null
                     && e.NewTicketCode.Contains(normalized))
            .Select(e => e.NewTicketCode!)
            .ToListAsync(ct);

        var isInSettlement = openEscrowCodes.Any(raw =>
            raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Any(code => string.Equals(code, normalized, StringComparison.OrdinalIgnoreCase)));

        if (isInSettlement)
        {
            throw Error("TICKET_IN_ESCROW_SETTLEMENT", 409);
        }
    }

    private static ResaleWorkflowException Error(string code, int status = 409) => new(code, status);

    /// <summary>How long a new operation belongs to the request that started it: up to three organizer calls.</summary>
    private TimeSpan InFlightGrace => TimeSpan.FromSeconds(Math.Max(30, _options.DeadlineSeconds * 3));

    private static string DeterministicUuid(string seed)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed))[..16];
        return new Guid(bytes).ToString("D");
    }

    private static string SessionKey(string id) => "session:" + id;

    private static string OpKey(string actor, string kind, string id) => $"op:{actor}:{kind}:{id}";

    public async Task<T?> Read<T>(string id, CancellationToken ct) where T : class
    {
        var row = await _db.CoreResaleRecords.FindAsync([id], ct);
        return row is null ? null : JsonSerializer.Deserialize<T>(row.Json);
    }

    public async Task Put<T>(string id, T value, CancellationToken ct)
    {
        var row = await _db.CoreResaleRecords.FindAsync([id], ct);
        if (row is null)
        {
            row = new CoreResaleRow { Id = id };
            _db.CoreResaleRecords.Add(row);
        }
        row.Json = JsonSerializer.Serialize(value);
    }

    private string Fingerprint(object value)
    {
        var key = Encoding.UTF8.GetBytes(_options.HmacKey);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        return Convert.ToHexString(HMACSHA256.HashData(key, bytes));
    }

    private static void ValidateUuid(string id)
    {
        if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != id)
        {
            throw Error("INVALID_REFERENCE", 400);
        }
    }

    private static long ComputeLockKey(string target)
    {
        if (string.IsNullOrEmpty(target))
        {
            throw Error("INVALID_REFERENCE", 400);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ts:resale:" + target));
        return BitConverter.ToInt64(hash, 0);
    }

    private async Task<T> Transaction<T>(Func<Task<T>> action, CancellationToken ct, string lockTarget)
    {
        var ownsTx = _db.Database.CurrentTransaction == null;
        var tx = ownsTx ? await _db.Database.BeginTransactionAsync(ct) : null;

        long lockKey = ComputeLockKey(lockTarget);
        if (_db.Database.IsRelational())
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
        }

        try
        {
            var result = await action();
            await _db.SaveChangesAsync(ct);
            if (tx != null)
            {
                await tx.CommitAsync(ct);
            }
            return result;
        }
        catch (Exception)
        {
            if (tx != null)
            {
                await tx.RollbackAsync(ct);
            }
            throw;
        }
        finally
        {
            if (tx != null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// A listing the system has already taken off the market on purpose: the event was cancelled, the seller
    /// was suspended, or the resale cutoff passed (Expired). Its organizer ticket must still be unlocked, so the
    /// organizer release may run even though the listing is no longer Verified (ADM-15, LST-19).
    /// </summary>
    private static readonly System.Linq.Expressions.Expression<Func<ResaleListing, bool>> ClosedBySystem = l =>
        l.ListingStatus == ListingStatus.Expired ||
        (l.ListingStatus == ListingStatus.Cancelled && (l.Event.Status == "CANCELLED" || !l.Seller.IsActive));

    private static readonly System.Linq.Expressions.Expression<Func<ResaleListing, bool>> ReleasableListing = l =>
        l.ListingStatus == ListingStatus.Verified ||
        l.ListingStatus == ListingStatus.Expired ||
        (l.ListingStatus == ListingStatus.Cancelled && (l.Event.Status == "CANCELLED" || !l.Seller.IsActive));

    private async Task<CoreSession> Owned(string seller, string id, CancellationToken ct)
    {
        ValidateUuid(seller);
        ValidateUuid(id);

        var session = await Read<CoreSession>(SessionKey(id), ct)
            ?? throw Error("VERIFICATION_NOT_FOUND", 404);

        if (session.Seller != seller)
        {
            throw Error("VERIFICATION_NOT_FOUND", 404);
        }

        return session;
    }

    private static string ListingIndexKey(Guid listingId) => $"listing:{listingId:D}";

    private static OperationContext Context(CoreSession s, CoreOperation op) => new()
    {
        OperationId = op.Id,
        VerificationId = s.Id,
        RequesterRef = s.Seller
    };

    private static VerificationReference Reference(CoreSession s) => new()
    {
        VerificationId = s.Id,
        RequesterRef = s.Seller
    };

    private static ChallengeView Challenge(CoreSession s) =>
        s.ChallengeJson is not null
            ? JsonParser.Default.Parse<ChallengeView>(s.ChallengeJson)
            : throw Error("CHALLENGE_NOT_READY");

    private static VerificationReceipt Receipt(CoreSession s) =>
        s.ReceiptJson is not null
            ? JsonParser.Default.Parse<VerificationReceipt>(s.ReceiptJson)
            : throw Error("VERIFICATION_NOT_READY");

    private VerificationResult Result(CoreSession s)
    {
        var challenge = s.ChallengeJson is null ? null : Challenge(s);
        var receipt = s.ReceiptJson is null ? null : Receipt(s);
        var isExpired = s.State == "OtpReady" && challenge?.ExpiresAt?.ToDateTimeOffset() <= _clock.GetUtcNow();
        var state = isExpired ? "OtpExpired" : s.State;

        return new VerificationResult(
            VerificationId: s.Id,
            Status: state,
            OperationId: s.PendingOperationId?.Split(':').Last(),
            ExpiresAt: challenge?.ExpiresAt?.ToDateTimeOffset(),
            ResendAfter: challenge?.ResendAfter?.ToDateTimeOffset(),
            DeliveryState: challenge?.DeliveryState.ToString(),
            OriginalPrice: receipt?.Ticket?.HasOriginalPrice == true ? receipt.Ticket.OriginalPrice : null,
            ListingId: s.ListingId,
            PrivateAccessToken: s.PrivateAccessToken
        );
    }

    private async Task<decimal> LoadEventMarkup(Guid eventId, CancellationToken ct)
    {
        if (!_db.Database.IsRelational())
        {
            return await _db.Events.AsNoTracking()
                .Where(e => e.Id == eventId)
                .Select(e => e.MaxResaleMarkupPercentage)
                .FirstOrDefaultAsync(ct);
        }

        return await _db.Database
            .SqlQuery<decimal>($@"
                SELECT COALESCE(max_resale_markup_percentage, 0) AS ""Value""
                FROM events
                WHERE id = {eventId}")
            .FirstOrDefaultAsync(ct);
    }

    private sealed record ResolvedTicketMapping(Guid EventId, Guid TierId);

    /// <summary>
    /// Finds the Core event and tier for an organizer ticket. A static mapping in configuration wins;
    /// otherwise the organizer catalog synced into Core is used (external event id + tier name = seat zone),
    /// which is how Origin Store tickets are resolved.
    /// </summary>
    private async Task<ResolvedTicketMapping?> ResolveMapping(VerificationReceipt receipt, CancellationToken ct)
    {
        var snapshot = receipt.Ticket;
        var configured = _options.Mappings.Values
            .Where(x => x.ExternalEventId == snapshot.ExternalEventId && x.ExternalTierId == snapshot.ExternalTierId)
            .ToArray();
        if (configured.Length == 1)
        {
            return new ResolvedTicketMapping(configured[0].EventId, configured[0].TierId);
        }

        if (configured.Length > 1 ||
            string.IsNullOrWhiteSpace(snapshot.ExternalEventId) ||
            string.IsNullOrWhiteSpace(snapshot.SeatZone))
        {
            return null;
        }

        Guid? organizerId = Guid.TryParse(snapshot.Ticket?.OrganizerId, out var parsedOrganizer) ? parsedOrganizer : null;
        var externalEventId = snapshot.ExternalEventId;
        var seatZone = snapshot.SeatZone.Trim().ToLower();
        var tiers = await _db.TicketTiers.AsNoTracking()
            .Where(t => t.Event.ExternalEventId == externalEventId &&
                        (organizerId == null || t.Event.OrganizerId == organizerId) &&
                        t.TierName.ToLower() == seatZone)
            .Select(t => new ResolvedTicketMapping(t.EventId, t.Id))
            .Take(2)
            .ToListAsync(ct);

        return tiers.Count == 1 ? tiers[0] : null;
    }

    private async Task<VerificationResult> WithEventDetails(
        VerificationResult result,
        VerificationReceipt receipt,
        ResolvedTicketMapping? mapping,
        CancellationToken ct)
    {
        var details = mapping is null
            ? null
            : await _db.TicketTiers.AsNoTracking()
                .Where(t => t.Id == mapping.TierId && t.EventId == mapping.EventId)
                .Select(t => new
                {
                    t.TierName,
                    EventName = t.Event.Name,
                    t.Event.Venue,
                    t.Event.EventStartAt,
                    OrganizerName = t.Event.Organizer.Name
                })
                .FirstOrDefaultAsync(ct);

        var snapshot = receipt.Ticket;
        return result with
        {
            EventName = details?.EventName ?? NullIfBlank(snapshot?.EventName),
            EventVenue = details?.Venue,
            EventStartAt = details?.EventStartAt,
            TierName = details?.TierName,
            SeatZone = NullIfBlank(snapshot?.SeatZone),
            OrganizerName = details?.OrganizerName
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<VerificationResult> ResultAsync(CoreSession s, CancellationToken ct)
    {
        var result = Result(s);
        if (s.ReceiptJson is null)
        {
            return result with
            {
                MarkupPercent = 0m,
                PriceCeiling = result.OriginalPrice
            };
        }

        var receipt = Receipt(s);
        var mapping = await ResolveMapping(receipt, ct);
        result = await WithEventDetails(result, receipt, mapping, ct);
        if (result.OriginalPrice is null or <= 0)
        {
            return result with
            {
                MarkupPercent = 0m,
                PriceCeiling = result.OriginalPrice
            };
        }

        var markup = mapping is null ? 0m : await LoadEventMarkup(mapping.EventId, ct);
        var ceiling = (long)ResaleListing.ComputePriceCeiling(result.OriginalPrice.Value, markup);
        return result with { MarkupPercent = markup, PriceCeiling = ceiling };
    }

    private async Task<(CoreSession Session, CoreOperation Operation)> Begin(
        string seller,
        string operationId,
        string kind,
        string? sessionId,
        object payload,
        string? ticket,
        CancellationToken ct,
        string? organizerId = null)
    {
        ValidateUuid(seller);
        ValidateUuid(operationId);

        var fingerprint = Fingerprint(new { sessionId, payload });
        var lockTarget = ticket ?? sessionId;
        if (string.IsNullOrEmpty(lockTarget))
        {
            throw Error("INVALID_REFERENCE", 400);
        }

        return await Transaction(async () =>
        {
            var key = OpKey(seller, kind, operationId);
            var previous = await Read<CoreOperation>(key, ct);
            if (previous is not null)
            {
                if (previous.Fingerprint != fingerprint)
                {
                    throw Error("IDEMPOTENCY_CONFLICT");
                }
                if (previous.State is "Rejected" or "Superseded")
                {
                    // Older event cancellations marked the listing Cancelled before calling Cancel,
                    // so the local Verified-only guard rejected this operation before any organizer call.
                    // Allow that exact failure to resume after the event has been cancelled.
                    var canResume = kind == "Cancel" && previous.State == "Rejected" &&
                        previous.Error == "LISTING_NOT_CANCELLABLE";
                    if (!canResume)
                    {
                        throw Error(previous.Error ?? "OPERATION_REJECTED");
                    }
                    var retrySession = await Owned(seller, previous.SessionId, ct);
                    if (retrySession.State != "Published" || retrySession.PendingOperationId != null ||
                        !await _db.ResaleListings.Where(l => l.Id == retrySession.ListingId).AnyAsync(ClosedBySystem, ct))
                    {
                        throw Error(previous.Error ?? "OPERATION_REJECTED");
                    }
                    previous.State = "Pending";
                    previous.Error = null;
                    previous.NextAttemptAt = _clock.GetUtcNow().Add(InFlightGrace);
                    retrySession.State = "CancelPending";
                    retrySession.PendingOperationId = key;
                    await Put(key, previous, ct);
                    await Put(SessionKey(retrySession.Id), retrySession, ct);
                    return (retrySession, previous);
                }
                return (await Owned(seller, previous.SessionId, ct), previous);
            }

            var sellerId = Guid.Parse(seller);
            var sellerProfile = await _db.ShadowUsers
                .SingleOrDefaultAsync(u => u.Id == sellerId, ct);

            if (sellerProfile == null && _allowDevelopmentProfileSync)
            {
                sellerProfile = await IdentityDevelopmentProfileSyncHelper.TryCreateShadowUserAsync(_db, sellerId, ct);
            }

            // A suspended seller may not start or publish anything, but taking a listing down must still work:
            // suspension itself cancels their listings and has to give the tickets back at the organizer (ADM-15).
            // A suspended seller's own requests never get here (their sessions are revoked), only system calls.
            if (sellerProfile == null || (!sellerProfile.IsActive && kind != "Cancel"))
            {
                throw Error("SELLER_NOT_ACTIVE", 403);
            }

            CoreSession session;
            if (kind == "Request")
            {
                if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 256)
                {
                    throw Error("INVALID_TICKET_CODE", 400);
                }

                // Chiều ngược lại (BR-L06 / Phương án C): Nếu vé đang trong quá trình khiếu nại (Disputed), cấm yêu cầu OTP đăng bán lại
                var hasActiveDispute = await _db.EscrowTransactions
                    .Where(e => (e.NewTicketCode != null && e.NewTicketCode.Contains(ticket))
                             || (e.Listing != null && e.Listing.OriginalTicketCode == ticket))
                    .AnyAsync(e => e.Status == EscrowStatus.Disputed || _db.Disputes.Any(d => d.EscrowId == e.Id && d.Status == DisputeStatus.Open), ct);

                if (hasActiveDispute)
                {
                    throw Error("TICKET_DISPUTED", 409);
                }

                // Do not allow reselling a newly purchased ticket while its purchase escrow is still in settlement
                await EnsureNotInPurchaseEscrowAsync(ticket, ct);

                session = new CoreSession
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Seller = seller,
                    TicketCode = ticket,
                    OrganizerId = organizerId
                };
            }
            else
            {
                session = await Owned(seller, sessionId!, ct);
                if (session.PendingOperationId is not null)
                {
                    throw Error("OPERATION_PENDING");
                }

                var allowed = kind switch
                {
                    "Resend" or "Confirm" => session.State == "OtpReady",
                    "Publish" => session.State == "Verified",
                    "Close" => session.State is "OtpReady" or "Verified" or "Rejected",
                    "Cancel" => session.State == "Published",
                    _ => false
                };

                if (!allowed)
                {
                    throw Error("INVALID_VERIFICATION_STATE");
                }
            }

            var op = new CoreOperation
            {
                Id = operationId,
                Kind = kind,
                SessionId = session.Id,
                Seller = seller,
                Fingerprint = fingerprint,
                // The request that starts the operation is still running it: the recovery worker only takes over
                // once that request has had time to finish, otherwise both run it at once (a listing inserted
                // twice, a session overwritten by an older copy).
                NextAttemptAt = _clock.GetUtcNow().Add(InFlightGrace)
            };

            if (payload is PublishBody publish)
            {
                session.Price = publish.ResalePrice;
            }

            session.State = kind + "Pending";
            session.PendingOperationId = key;
            session.UpdatedAt = _clock.GetUtcNow();

            await Put(key, op, ct);
            await Put(SessionKey(session.Id), session, ct);

            return (session, op);
        }, ct, lockTarget);
    }

    public Task<VerificationResult> Request(string seller, string key, string ticket, CancellationToken ct)
        => Request(seller, key, ticket, ct, null);

    public async Task<VerificationResult> Request(string seller, string key, string ticket, CancellationToken ct, string? organizerId)
    {
        var (s, op) = await Begin(seller, key, "Request", null, new { ticket, organizerId }, ticket, ct, organizerId);
        return op.State == "Succeeded" ? await ResultAsync(s, ct) : await Execute(s, op, null, ct);
    }

    public async Task<VerificationResult> Resend(string seller, string id, string key, CancellationToken ct)
    {
        var (s, op) = await Begin(seller, key, "Resend", id, new { }, null, ct);
        return op.State == "Succeeded" ? await ResultAsync(s, ct) : await Execute(s, op, null, ct);
    }

    public async Task<VerificationResult> Confirm(string seller, string id, string key, string otp, CancellationToken ct)
    {
        if (otp is null || otp.Length > 32)
        {
            throw Error("INVALID_OTP_FORMAT", 400);
        }

        var (s, op) = await Begin(seller, key, "Confirm", id, new { otp }, null, ct);
        return op.State == "Succeeded" ? await ResultAsync(s, ct) : await Execute(s, op, otp, ct);
    }

    private static bool Uncertain(RpcException ex) =>
        ex.StatusCode is StatusCode.Unavailable
            or StatusCode.DeadlineExceeded
            or StatusCode.Cancelled
            or StatusCode.Internal
            or StatusCode.Unknown;

    private static string SafeCode(RpcException ex)
    {
        try
        {
            var trailer = ex.Trailers.FirstOrDefault(x => x.Key == ResaleErrors.Trailer);
            var code = trailer is null ? "ORGANIZER_REJECTED" : BusinessError.Parser.ParseFrom(trailer.ValueBytes).Code;
            return code.Length <= 80 && code.All(c => c is >= 'A' and <= 'Z' or '_') ? code : "ORGANIZER_REJECTED";
        }
        catch
        {
            return "ORGANIZER_REJECTED";
        }
    }

    private async Task<VerificationResult> Execute(CoreSession s, CoreOperation op, string? otp, CancellationToken ct)
    {
        try
        {
            IMessage response = op.Kind switch
            {
                "Request" => await _gateway.Request(new RequestTicketOtpRequest
                {
                    Operation = Context(s, op),
                    Ticket = new TicketReference { OrganizerId = s.OrganizerId ?? _options.OrganizerId, TicketCode = s.TicketCode }
                }, ct),

                "Resend" => await _gateway.Resend(new ResendTicketOtpRequest
                {
                    Operation = Context(s, op),
                    ChallengeId = Challenge(s).ChallengeId,
                    ExpectedGeneration = Challenge(s).Generation
                }, ct),

                "Confirm" => await _gateway.Confirm(new ConfirmOtpAndLockRequest
                {
                    Operation = Context(s, op),
                    ChallengeId = Challenge(s).ChallengeId,
                    ExpectedGeneration = Challenge(s).Generation,
                    Otp = otp!
                }, ct),

                _ => throw Error("INVALID_OPERATION")
            };

            return await Complete(s, op, response, ct);
        }
        catch (RpcException ex) when (Uncertain(ex))
        {
            return Result(await Owned(s.Seller, s.Id, ct));
        }
        catch (RpcException ex)
        {
            var code = SafeCode(ex);
            if (op.Kind == "Request" && code is "TICKET_NOT_FOUND" or "TICKET_NOT_AVAILABLE")
            {
                code = "TICKET_NOT_ELIGIBLE";
            }

            await Reject(s, op, code, ct);
            var httpStatus = ex.StatusCode switch
            {
                StatusCode.ResourceExhausted => 429,
                StatusCode.InvalidArgument => 400,
                _ => 409
            };
            throw Error(code, httpStatus);
        }
    }

    private async Task Reject(CoreSession s, CoreOperation op, string code, CancellationToken ct) =>
        await Transaction(async () =>
        {
            var fresh = await Owned(s.Seller, s.Id, ct);
            var key = OpKey(s.Seller, op.Kind, op.Id);
            if (fresh.PendingOperationId != key)
            {
                return false;
            }

            op.State = "Rejected";
            op.Error = code;
            fresh.State = op.Kind switch
            {
                "Request" => "Rejected",
                "Confirm" or "Resend" => "OtpReady",
                "Publish" => "Verified",
                "Cancel" => "Published",
                _ => "NeedsReview"
            };
            fresh.PendingOperationId = null;

            await Put(key, op, ct);
            await Put(SessionKey(fresh.Id), fresh, ct);
            return true;
        }, ct, s.Id);

    private async Task<VerificationResult> Complete(CoreSession s, CoreOperation op, IMessage response, CancellationToken ct) =>
        await Transaction(async () =>
        {
            var fresh = await Owned(s.Seller, s.Id, ct);
            var key = OpKey(s.Seller, op.Kind, op.Id);
            if (fresh.PendingOperationId != key)
            {
                return await ResultAsync(fresh, ct);
            }

            if (response is ChallengeView challenge)
            {
                if (challenge.VerificationId != s.Id || challenge.Generation == 0 ||
                    string.IsNullOrEmpty(challenge.ChallengeId) ||
                    challenge.ExpiresAt is null || challenge.ResendAfter is null)
                {
                    throw Error("INVALID_ORGANIZER_RESPONSE", 502);
                }
                fresh.ChallengeJson = JsonFormatter.Default.Format(challenge);
                fresh.State = "OtpReady";
            }
            else if (response is VerificationReceipt receipt)
            {
                if (receipt.Operation is null || !receipt.Operation.Equals(Context(s, op)) ||
                    receipt.Ticket?.Ticket?.OrganizerId != _options.OrganizerId ||
                    receipt.Ticket.Ticket.TicketCode != s.TicketCode ||
                    receipt.ChallengeId != Challenge(s).ChallengeId ||
                    receipt.ChallengeGeneration != Challenge(s).Generation ||
                    !receipt.Ticket.HasOriginalPrice ||
                    receipt.ResaleLock is null ||
                    receipt.ResaleLock.Generation == 0 ||
                    string.IsNullOrEmpty(receipt.ResaleLock.LockId))
                {
                    throw Error("INVALID_ORGANIZER_RESPONSE", 502);
                }

                VndAmount.ToDatabase(receipt.Ticket.OriginalPrice);
                fresh.ReceiptJson = JsonFormatter.Default.Format(receipt);
                fresh.State = "Verified";
            }
            else
            {
                throw Error("INVALID_ORGANIZER_RESPONSE", 502);
            }

            op.State = "Succeeded";
            fresh.PendingOperationId = null;
            fresh.UpdatedAt = _clock.GetUtcNow();

            await Put(key, op, ct);
            await Put(SessionKey(fresh.Id), fresh, ct);
            return await ResultAsync(fresh, ct);
        }, ct, s.Id);

    public async Task<VerificationResult> Get(string seller, string id, CancellationToken ct)
    {
        var s = await Owned(seller, id, ct);
        if (s.PendingOperationId is null)
        {
            return await ResultAsync(s, ct);
        }

        var op = await Read<CoreOperation>(s.PendingOperationId, ct);
        if (op is null)
        {
            throw Error("OPERATION_NOT_FOUND", 500);
        }

        return await Recover(s, op, ct);
    }

    private async Task<VerificationResult> Recover(CoreSession s, CoreOperation op, CancellationToken ct)
    {
        if (op.Kind is "Close" or "Cancel")
        {
            return await Release(s, op, ct);
        }
        if (op.Kind == "Publish")
        {
            return await PublishClaimed(s, op, s.Price!.Value, s.PrivateAccessToken != null, ct, s.BundleId, s.IsBundleAllOrNothing, s.BundleTotalTickets);
        }

        var kind = op.Kind switch
        {
            "Request" => OperationKind.RequestOtp,
            "Resend" => OperationKind.ResendOtp,
            _ => OperationKind.ConfirmAndLock
        };

        try
        {
            var result = await _gateway.Operation(new GetOperationRequest
            {
                Verification = Reference(s),
                OperationId = op.Id,
                Kind = kind
            }, ct);

            if (!result.Operation.Equals(Context(s, op)) || result.Kind != kind)
            {
                throw Error("INVALID_ORGANIZER_RESPONSE", 502);
            }
            if (result.State == OperationState.Rejected)
            {
                await Reject(s, op, result.Rejection?.Code ?? "ORGANIZER_REJECTED", ct);
                return await ResultAsync(await Owned(s.Seller, s.Id, ct), ct);
            }
            if (result.State == OperationState.Succeeded)
            {
                IMessage response = kind == OperationKind.ConfirmAndLock ? result.Receipt : result.Challenge;
                if (response is null)
                {
                    throw Error("INVALID_ORGANIZER_RESPONSE", 502);
                }
                return await Complete(s, op, response, ct);
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            if (op.Kind is "Request" or "Resend")
            {
                return await Execute(s, op, null, ct);
            }
        }
        catch (RpcException ex) when (Uncertain(ex))
        {
        }

        return await ResultAsync(s, ct);
    }

    public async Task<VerificationResult> Publish(string seller, string key, PublishBody body, CancellationToken ct)
    {
        return await PublishCore(seller, key, body, ct, null, false, 1);
    }

    public async Task<VerificationResult> PublishBundleItem(
        string seller,
        string key,
        PublishBody body,
        Guid bundleId,
        int bundleTotalTickets,
        bool allOrNothing,
        CancellationToken ct)
    {
        if (bundleId == Guid.Empty)
        {
            throw Error("INVALID_BUNDLE_REFERENCE", 400);
        }
        if (bundleTotalTickets is < 2 or > ResaleListing.MaxBundleTickets)
        {
            throw Error("BUNDLE_SIZE_OUT_OF_RANGE", 400);
        }

        return await PublishCore(seller, key, body, ct, bundleId, allOrNothing, bundleTotalTickets);
    }

    private async Task<VerificationResult> PublishCore(
        string seller,
        string key,
        PublishBody body,
        CancellationToken ct,
        Guid? bundleId,
        bool isBundleAllOrNothing,
        int bundleTotalTickets)
    {
        if (body.ResalePrice <= 0 || body.ResalePrice > VndAmount.MaxDatabaseValue)
        {
            throw Error("INVALID_VND_PRICE", 422);
        }

        // BR-L07: strictly above the minimum seller fee, otherwise the seller would be paid nothing.
        var feeConfig = await _settingRepository.GetResaleFeeConfigAsync(ct);
        if (body.ResalePrice <= feeConfig.MinimumSellerFee)
        {
            throw Error("PRICE_BELOW_MINIMUM_SELLER_FEE", 422);
        }

        // A listing without a payout destination can be sold but can never be
        // settled. Sync the Identity-owned bank account before locking the
        // organizer ticket, then reject the publish request if it is absent.
        ValidateUuid(seller);
        var sellerId = Guid.Parse(seller);
        var sellerProfile = await _db.ShadowUsers
            .SingleOrDefaultAsync(user => user.Id == sellerId, ct);
        if (sellerProfile == null || !sellerProfile.IsActive)
        {
            throw Error("SELLER_NOT_ACTIVE", 403);
        }

        if (!HasPayoutAccount(sellerProfile))
        {
            var synced = await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, sellerProfile, ct);
            if (synced)
            {
                await _db.SaveChangesAsync(ct);
            }
        }

        if (!HasPayoutAccount(sellerProfile))
        {
            throw Error("PAYOUT_ACCOUNT_REQUIRED", 422);
        }

        // BR-E04: a malformed account number would only fail at payout time, after the sale. Re-read it
        // from Identity once (the seller may have just fixed it), then refuse the listing.
        if (!PayoutAccountRules.IsValidAccountNumber(sellerProfile.PayoutAccountNumber.Trim()))
        {
            if (await IdentityBankSyncHelper.TrySyncUserBankFromIdentityAsync(_db, sellerProfile, ct))
            {
                await _db.SaveChangesAsync(ct);
            }

            if (!PayoutAccountRules.IsValidAccountNumber(sellerProfile.PayoutAccountNumber.Trim()))
            {
                throw Error("PAYOUT_ACCOUNT_INVALID", 422);
            }
        }

        var (s, op) = await Begin(seller, key, "Publish", body.VerificationId, body, null, ct);
        if (op.State == "Succeeded")
        {
            return await ResultAsync(s, ct);
        }

        s = await Transaction(async () =>
        {
            var fresh = await Owned(seller, s.Id, ct);
            if (fresh.PendingOperationId == OpKey(seller, "Publish", key))
            {
                fresh.Price = body.ResalePrice;
                fresh.BundleId = bundleId;
                fresh.IsBundleAllOrNothing = isBundleAllOrNothing;
                fresh.BundleTotalTickets = bundleTotalTickets;
                await Put(SessionKey(fresh.Id), fresh, ct);
            }
            return fresh;
        }, ct, s.Id);

        return await PublishClaimed(s, op, body.ResalePrice, body.IsPrivate, ct, bundleId, isBundleAllOrNothing, bundleTotalTickets);
    }

    private static bool HasPayoutAccount(ShadowUser user) =>
        PayoutAccountRules.IsPresent(user.PayoutAccountNumber) &&
        !string.IsNullOrWhiteSpace(user.PayoutBankCode) &&
        !string.IsNullOrWhiteSpace(user.PayoutAccountName);

    private async Task<VerificationResult> PublishClaimed(
        CoreSession s,
        CoreOperation op,
        long price,
        bool isPrivate,
        CancellationToken ct,
        Guid? bundleId = null,
        bool isBundleAllOrNothing = false,
        int bundleTotalTickets = 1)
    {
        try
        {
            var receipt = Receipt(s);
            var mapping = await ResolveMapping(receipt, ct) ?? throw Error("TICKET_MAPPING_NOT_CONFIGURED");
            var markup = await LoadEventMarkup(mapping.EventId, ct);
            var ceiling = (long)ResaleListing.ComputePriceCeiling(receipt.Ticket.OriginalPrice, markup);
            if (price <= 0 || price > ceiling)
            {
                throw Error("PRICE_EXCEEDS_CEILING", 422);
            }

            var locked = await _gateway.Lock(new GetResaleLockRequest
            {
                Verification = Reference(s),
                LockId = receipt.ResaleLock.LockId
            }, ct);

            if (locked.State != LockState.Held ||
                !locked.ResaleLock.Equals(receipt.ResaleLock) ||
                !locked.Verification.Equals(Reference(s)) ||
                !locked.Ticket.Equals(receipt.Ticket.Ticket))
            {
                throw Error("LOCK_NOT_HELD");
            }

            return await Transaction(async () =>
            {
                var fresh = await Owned(s.Seller, s.Id, ct);
                if (fresh.PendingOperationId != OpKey(s.Seller, op.Kind, op.Id))
                {
                    return Result(fresh);
                }

                var organizerStr = receipt.Ticket?.Ticket?.OrganizerId;
                if (string.IsNullOrWhiteSpace(organizerStr)) organizerStr = s.OrganizerId;
                if (string.IsNullOrWhiteSpace(organizerStr)) organizerStr = _options.OrganizerId;
                var organizer = Guid.TryParse(organizerStr, out var parsedOrg) ? parsedOrg : Guid.Parse(_options.OrganizerId);
                var now = _clock.GetUtcNow();

                // Re-check right before publishing in case verification started before or concurrently
                await EnsureNotInPurchaseEscrowAsync(s.TicketCode, ct);

                // BR-L04: the market closes at the admin cutoff (Escrow Buffer > cutoff), not only at the
                // organizer's stored ResaleDeadline, so a longer cutoff also stops new listings (LST-19).
                var cutoff = await ResaleCutoff.GetAsync(_bufferSettings, ct);
                var eventInfo = await _db.TicketTiers
                    .Where(t => t.Id == mapping.TierId
                             && t.EventId == mapping.EventId
                             && t.Event.OrganizerId == organizer
                             && t.Event.Status == "UPCOMING")
                    .Select(t => new { t.Event.ResaleDeadline, t.Event.EventStartAt })
                    .FirstOrDefaultAsync(ct);

                if (eventInfo is null
                    || eventInfo.ResaleDeadline <= now
                    || eventInfo.EventStartAt <= now
                    || ResaleCutoff.IsPast(eventInfo.EventStartAt, cutoff, now))
                {
                    throw Error("EVENT_NOT_AVAILABLE");
                }

                var id = Guid.NewGuid();
                var seller = Guid.Parse(s.Seller);
                var original = VndAmount.ToDatabase(receipt.Ticket.OriginalPrice);
                var resale = VndAmount.ToDatabase(price);
                string? privateToken = isPrivate
                    ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
                    : null;

                var ticket = await _db.Tickets
                    .FirstOrDefaultAsync(t => t.TicketCode == s.TicketCode && t.EventId == mapping.EventId, ct);
                if (ticket == null)
                {
                    ticket = new Ticket
                    {
                        Id = Guid.NewGuid(),
                        EventId = mapping.EventId,
                        TierId = mapping.TierId,
                        CurrentOwnerId = seller,
                        TicketCode = s.TicketCode,
                        OriginalPrice = original,
                        SeatZone = receipt.Ticket?.SeatZone,
                        Status = TicketStatus.LockedForResale,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    await _db.Tickets.AddAsync(ticket, ct);
                }
                else
                {
                    ticket.Status = TicketStatus.LockedForResale;
                    ticket.UpdatedAt = now;
                }

                var listing = new ResaleListing
                {
                    Id = id,
                    TicketId = ticket.Id,
                    Ticket = ticket,
                    EventId = mapping.EventId,
                    TierId = mapping.TierId,
                    SellerId = seller,
                    OriginalTicketCode = s.TicketCode,
                    OriginalPrice = original,
                    ResalePrice = resale,
                    AppliedMarkupPercentage = markup,
                    IsPrivate = isPrivate,
                    PrivateAccessToken = privateToken,
                    VerificationStatus = VerificationStatus.Verified,
                    ListingStatus = ListingStatus.Verified,
                    BundleId = bundleId,
                    IsBundleAllOrNothing = isBundleAllOrNothing,
                    BundleTotalTickets = bundleTotalTickets > 0 ? bundleTotalTickets : 1,
                    SeatZone = receipt.Ticket?.SeatZone,
                    OrganizerVerificationId = fresh.Id,
                    OrganizerLockId = receipt.ResaleLock.LockId,
                    OrganizerLockGeneration = checked((long)receipt.ResaleLock.Generation),
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _db.ResaleListings.Add(listing);

                // Chiều 1 (BR-L06 / Phương án C): Nếu vé này từng được người bán hiện tại mua trên sàn,
                // việc đăng bán lại cấu thành hành vi xác nhận vé hợp lệ -> Phong tỏa vĩnh viễn quyền Dispute của Escrow trước.
                var upstreamEscrows = await _db.EscrowTransactions
                    .Where(e => e.BuyerId == seller
                             && e.NewTicketCode != null
                             && e.NewTicketCode.Contains(s.TicketCode)
                             && e.Status == EscrowStatus.Locked
                             && !e.DisputeWaived)
                    .ToListAsync(ct);

                foreach (var upstream in upstreamEscrows)
                {
                    var tokens = (upstream.NewTicketCode ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (tokens.Contains(s.TicketCode, StringComparer.OrdinalIgnoreCase))
                    {
                        upstream.DisputeWaived = true;
                        upstream.DisputeWaivedAt = now; // BR-L06: Recorded Consent Waiver timestamp
                        upstream.UpdatedAt = now;
                    }
                }

                fresh.State = "Published";
                fresh.ListingId = id;
                fresh.PendingOperationId = null;
                fresh.Price = price;
                fresh.PrivateAccessToken = privateToken;
                op.State = "Succeeded";

                await Put(SessionKey(fresh.Id), fresh, ct);
                await Put(OpKey(s.Seller, op.Kind, op.Id), op, ct);
                // Store reverse index: listingId → verificationId for fast lookup by REST cancel endpoint
                await Put(ListingIndexKey(id), new ListingIndex { VerificationId = fresh.Id, Seller = fresh.Seller }, ct);
                return Result(fresh);
            }, ct, s.Id);
        }
        catch (RpcException ex) when (Uncertain(ex))
        {
            return Result(s);
        }
        catch (RpcException ex)
        {
            await Reject(s, op, SafeCode(ex), ct);
            throw Error(SafeCode(ex));
        }
        catch (ResaleWorkflowException ex)
        {
            await Reject(s, op, ex.Code, ct);
            throw;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            try
            {
                await Release(s, op, ct);
            }
            catch
            {
                // Best-effort release to unblock original ticket in MockOrganizer
            }

            await Reject(s, op, "TICKET_ALREADY_LISTED", ct);
            throw Error("TICKET_ALREADY_LISTED");
        }
    }

    public async Task<VerificationResult> Close(string seller, string id, string key, CancellationToken ct)
    {
        ValidateUuid(key);

        var isAlreadyClosed = false;
        await Transaction(async () =>
        {
            var s = await Owned(seller, id, ct);
            if (s.State == "Closed")
            {
                isAlreadyClosed = true;
                return true;
            }
            if (s.State is "RequestPending" or "ConfirmPending" or "ResendPending")
            {
                if (s.PendingOperationId is not null && await Read<CoreOperation>(s.PendingOperationId, ct) is { } old)
                {
                    old.State = "Superseded";
                    await Put(s.PendingOperationId, old, ct);
                }
                s.PendingOperationId = null;
                s.State = "Rejected";
                await Put(SessionKey(id), s, ct);
            }
            return true;
        }, ct, id);

        if (isAlreadyClosed)
        {
            return Result(await Owned(seller, id, ct));
        }

        var (session, op) = await Begin(seller, key, "Close", id, new { }, null, ct);
        return op.State == "Succeeded" ? Result(session) : await Release(session, op, ct);
    }

    public async Task<IReadOnlyList<ActiveVerificationSessionDto>> GetActiveSessions(string seller, CancellationToken ct)
    {
        ValidateUuid(seller);
        var rows = await _db.CoreResaleRecords.AsNoTracking()
            .Where(x => x.Id.StartsWith("session:"))
            .ToListAsync(ct);

        var openSessions = rows
            .Select(r => JsonSerializer.Deserialize<CoreSession>(r.Json))
            .Where(s => s is not null
                     && s.Seller == seller
                     && s.State is "OtpReady" or "ConfirmPending" or "Verified" or "PublishPending")
            .OrderByDescending(s => s!.UpdatedAt)
            .ToList();

        var results = new List<ActiveVerificationSessionDto>(openSessions.Count);
        foreach (var session in openSessions)
        {
            var enriched = await ResultAsync(session!, ct);
            results.Add(new ActiveVerificationSessionDto(
                VerificationId: session!.Id,
                TicketCode: session.TicketCode,
                State: enriched.Status,
                OrganizerId: session.OrganizerId,
                OriginalPrice: enriched.OriginalPrice,
                PriceCeiling: enriched.PriceCeiling,
                MarkupPercent: enriched.MarkupPercent,
                EventName: enriched.EventName,
                EventVenue: enriched.EventVenue,
                EventStartAt: enriched.EventStartAt,
                TierName: enriched.TierName,
                SeatZone: enriched.SeatZone,
                OrganizerName: enriched.OrganizerName,
                ExpiresAt: enriched.ExpiresAt,
                UpdatedAt: session.UpdatedAt));
        }

        return results;
    }

    public async Task ForceCloseByStaffAsync(string verificationId, string staffId, CancellationToken ct)
    {
        ValidateUuid(verificationId);
        var session = await Read<CoreSession>(SessionKey(verificationId), ct)
            ?? throw Error("VERIFICATION_NOT_FOUND", 404);

        if (session.State is "Closed" or "Rejected")
        {
            return;
        }

        if (session.State == "Published")
        {
            throw Error("VERIFICATION_ALREADY_PUBLISHED", 409);
        }

        if (session.State == "PublishPending" || session.PendingOperationId is not null)
        {
            await Transaction(async () =>
            {
                var fresh = await Read<CoreSession>(SessionKey(verificationId), ct)
                    ?? throw Error("VERIFICATION_NOT_FOUND", 404);
                if (fresh.PendingOperationId is not null && await Read<CoreOperation>(fresh.PendingOperationId, ct) is { } old)
                {
                    old.State = "Superseded";
                    await Put(fresh.PendingOperationId, old, ct);
                }

                fresh.PendingOperationId = null;
                if (fresh.State == "PublishPending")
                {
                    fresh.State = "Verified";
                }
                fresh.UpdatedAt = _clock.GetUtcNow();
                await Put(SessionKey(fresh.Id), fresh, ct);
                return true;
            }, ct, verificationId);
        }

        await Close(session.Seller, verificationId, DeterministicUuid($"staff-close:{staffId}:{verificationId}"), ct);
    }

    public async Task<VerificationResult> Cancel(string seller, string id, string key, CancellationToken ct)
    {
        var (s, op) = await Begin(seller, key, "Cancel", id, new { }, null, ct);
        return op.State == "Succeeded" ? Result(s) : await Release(s, op, ct);
    }

    private async Task<VerificationResult> Release(CoreSession s, CoreOperation op, CancellationToken ct)
    {
        try
        {
            if (op.Kind == "Cancel")
            {
                await Transaction(async () =>
                {
                    var fresh = await Owned(s.Seller, s.Id, ct);
                    if (fresh.State == "Closed")
                    {
                        return true;
                    }

                    var cancellable = await _db.ResaleListings
                        .Where(l => l.Id == s.ListingId)
                        .AnyAsync(ReleasableListing, ct);

                    if (!cancellable)
                    {
                        throw Error("LISTING_NOT_CANCELLABLE");
                    }
                    return true;
                }, ct, s.Id);
            }

            var closed = await _gateway.Close(new CloseVerificationRequest
            {
                Operation = Context(s, op)
            }, ct);

            if (!closed.Verification.Equals(Reference(s)) || closed.State != VerificationState.Closed)
            {
                throw Error("INVALID_ORGANIZER_RESPONSE", 502);
            }

            if (closed.CurrentLock is { State: LockState.Held } locked)
            {
                var released = await _gateway.Release(new ReleaseResaleLockRequest
                {
                    Operation = Context(s, op),
                    LockId = locked.ResaleLock.LockId,
                    ExpectedLockGeneration = locked.ResaleLock.Generation,
                    Reason = op.Kind == "Cancel" ? ReleaseReason.ListingCancelled : ReleaseReason.VerificationAbandoned
                }, ct);

                if (released.ResaleLock?.State != LockState.Released ||
                    !released.ResaleLock.ResaleLock.Equals(locked.ResaleLock))
                {
                    throw Error("INVALID_ORGANIZER_RESPONSE", 502);
                }
            }

            return await Transaction(async () =>
            {
                var fresh = await Owned(s.Seller, s.Id, ct);
                if (fresh.PendingOperationId != OpKey(s.Seller, op.Kind, op.Id))
                {
                    return Result(fresh);
                }

                if (fresh.ListingId.HasValue)
                {
                    var now = _clock.GetUtcNow();
                    var listing = await _db.ResaleListings
                        .Where(l => l.Id == fresh.ListingId)
                        .FirstOrDefaultAsync(ReleasableListing, ct);

                    if (listing is null)
                    {
                        throw Error("LISTING_NOT_CANCELLABLE");
                    }

                    // An Expired listing keeps its status so the seller still sees why it left the market.
                    if (listing.ListingStatus == ListingStatus.Verified)
                    {
                        listing.ListingStatus = ListingStatus.Cancelled;
                    }
                    listing.UpdatedAt = now;
                }

                fresh.State = "Closed";
                fresh.PendingOperationId = null;
                op.State = "Succeeded";

                await Put(SessionKey(fresh.Id), fresh, ct);
                await Put(OpKey(s.Seller, op.Kind, op.Id), op, ct);
                return Result(fresh);
            }, ct, s.Id);
        }
        catch (RpcException ex) when (Uncertain(ex))
        {
            return Result(s);
        }
        catch (RpcException)
        {
            return Result(s);
        }
        catch (ResaleWorkflowException ex)
        {
            await Reject(s, op, ex.Code, ct);
            throw;
        }
    }

    public async Task<List<ListingResult>> Marketplace(int page, int size, CancellationToken ct)
    {
        if (page < 1 || size is < 1 or > 100)
        {
            throw Error("INVALID_PAGINATION", 400);
        }

        var offset = checked((long)(page - 1) * size);
        var rows = await _db.Database.SqlQuery<MarketRow>($@"
            SELECT l.id AS ""Id"", l.event_id AS ""EventId"", l.tier_id AS ""TierId"", l.resale_price AS ""Price"" 
            FROM resale_listings l 
            JOIN core_resale_records r ON r.""Id"" LIKE 'session:%' AND r.""Json""->>'ListingId' = l.id::text 
            WHERE l.is_private = false 
              AND l.listing_status = 'Verified' 
              AND r.""Json""->>'State' = 'Published' 
            ORDER BY l.created_at DESC, l.id 
            LIMIT {size} OFFSET {offset}
        ").ToListAsync(ct);

        return rows.Select(x => new ListingResult(x.Id, x.EventId, x.TierId, VndAmount.FromDatabase(x.Price))).ToList();
    }

    public async Task RecoverPending(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var rows = await _db.CoreResaleRecords.AsNoTracking()
            .Where(x => x.Id.StartsWith("op:"))
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            var op = JsonSerializer.Deserialize<CoreOperation>(row.Json)!;
            if (op.State != "Pending" || op.NextAttemptAt > now)
            {
                continue;
            }

            CoreSession? s;
            try
            {
                s = await Owned(op.Seller, op.SessionId, ct);
            }
            catch (ResaleWorkflowException ex) when (ex.Code == "VERIFICATION_NOT_FOUND")
            {
                s = null;
            }

            if (s is not null && s.PendingOperationId != row.Id)
            {
                continue;
            }

            var retryScheduled = await Transaction(async () =>
            {
                var current = await Read<CoreOperation>(row.Id, ct);
                if (current is not { State: "Pending" })
                {
                    return false;
                }

                current.Attempts++;
                current.NextAttemptAt = now.AddSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(current.Attempts, 6))));
                await Put(row.Id, current, ct);
                return true;
            }, ct, row.Id);

            if (!retryScheduled)
            {
                continue;
            }

            if (s is null)
            {
                _logger.LogWarning(
                    "Skipping resale operation {OperationId} because its owned verification session {VerificationId} could not be found.",
                    op.Id, op.SessionId);
                continue;
            }

            try
            {
                await Recover(s, op, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Reconciliation logs retained in durable state without leaking secrets
            }
        }

        // Release organizer locks left dangling when sellers abandon verification before publishing.
        var abandonedCutoff = now.AddMinutes(-Math.Max(1, _options.AbandonedVerificationMinutes));
        var sessionRows = await _db.CoreResaleRecords.AsNoTracking()
            .Where(x => x.Id.StartsWith("session:"))
            .ToListAsync(ct);

        foreach (var row in sessionRows)
        {
            CoreSession? s;
            try
            {
                s = JsonSerializer.Deserialize<CoreSession>(row.Json);
            }
            catch
            {
                continue;
            }

            if (s is null
                || s.PendingOperationId is not null
                || s.State is not ("Verified" or "OtpReady")
                || s.UpdatedAt > abandonedCutoff)
            {
                continue;
            }

            try
            {
                await Close(s.Seller, s.Id, DeterministicUuid("auto-release:" + s.Id), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Next sweep retries if organizer was unreachable.
            }
        }
    }

    public sealed class MarketRow
    {
        public Guid Id { get; set; }
        public Guid EventId { get; set; }
        public Guid TierId { get; set; }
        public decimal Price { get; set; }
    }

    private sealed class ListingIndex
    {
        public string VerificationId { get; set; } = string.Empty;
        public string Seller { get; set; } = string.Empty;
    }

    /// <summary>
    /// Hủy tin đăng bán vé qua listingId: Tra cứu verificationId từ index, rồi gọi Cancel workflow.
    /// Được dùng bởi REST endpoint POST /api/v1/resale-listings/{id}/cancel (SCRUM-33).
    /// </summary>
    public async Task CancelByListingId(string seller, Guid listingId, string key, CancellationToken ct)
    {
        var index = await Read<ListingIndex>(ListingIndexKey(listingId), ct);
        if (index is not null && index.Seller == seller)
        {
            // A repeated event-cancellation request also revisits listings already unlocked.
            var session = await Owned(seller, index.VerificationId, ct);
            if (session.State == "Closed")
            {
                return;
            }
            await Cancel(seller, index.VerificationId, key, ct);
            return;
        }

        // Seeded/legacy listings may not have the Core workflow index. Release
        // through the durable binding stored with the listing so cancelling a
        // listing always re-enables the seller's original Organizer ticket.
        var binding = await _db.ResaleListings
            .AsNoTracking()
            .Where(l => l.Id == listingId)
            .Select(l => new
            {
                l.SellerId,
                l.OrganizerVerificationId,
                l.OrganizerLockId,
                l.OrganizerLockGeneration
            })
            .SingleOrDefaultAsync(ct);

        if (binding is null ||
            !string.Equals(binding.SellerId.ToString("D"), seller, StringComparison.OrdinalIgnoreCase))
        {
            throw Error("LISTING_NOT_FOUND", 404);
        }

        if (string.IsNullOrWhiteSpace(binding.OrganizerVerificationId) ||
            string.IsNullOrWhiteSpace(binding.OrganizerLockId) ||
            !binding.OrganizerLockGeneration.HasValue ||
            binding.OrganizerLockGeneration.Value <= 0)
        {
            throw Error("ORGANIZER_BINDING_NOT_FOUND", 409);
        }

        var released = await _gateway.Release(new ReleaseResaleLockRequest
        {
            Operation = new OperationContext
            {
                OperationId = key,
                VerificationId = binding.OrganizerVerificationId,
                RequesterRef = seller
            },
            LockId = binding.OrganizerLockId,
            ExpectedLockGeneration = checked((ulong)binding.OrganizerLockGeneration.Value),
            Reason = ReleaseReason.ListingCancelled
        }, ct);

        if (released.Outcome is not (ReleaseOutcome.Released or ReleaseOutcome.AlreadyReleased) ||
            released.ResaleLock?.State != LockState.Released)
        {
            throw Error("ORGANIZER_UNLOCK_FAILED", 502);
        }
    }

    /// <summary>
    /// Sang tên vé chính chủ qua ListingId: Tra cứu verificationId từ index, lấy LockId và gọi TransferOwnership sang BTC.
    /// </summary>
    public async Task<TransferOwnershipResponse> TransferOwnershipByListingId(
        Guid listingId,
        Guid buyerId,
        string buyerEmail,
        string buyerName,
        string? buyerPhone,
        CancellationToken ct)
    {
        var binding = await _db.ResaleListings
            .AsNoTracking()
            .Where(l => l.Id == listingId)
            .Select(l => new
            {
                l.SellerId,
                l.OrganizerVerificationId,
                l.OrganizerLockId,
                l.OrganizerLockGeneration
            })
            .SingleOrDefaultAsync(ct);

        if (binding == null ||
            string.IsNullOrWhiteSpace(binding.OrganizerVerificationId) ||
            string.IsNullOrWhiteSpace(binding.OrganizerLockId) ||
            !binding.OrganizerLockGeneration.HasValue ||
            binding.OrganizerLockGeneration.Value <= 0)
        {
            // A listing without a durable Organizer binding cannot be safely
            // transferred. The webhook handler will compensate and queue a
            // refund instead of issuing the seller's old QR to the buyer.
            return new TransferOwnershipResponse();
        }

        // BR-E08: the operation belongs to one order. If the organizer is later told "this never happened"
        // the operation is fenced for good, and the same buyer must still be able to buy this listing again.
        var escrowId = await _db.EscrowTransactions
            .AsNoTracking()
            .Where(e => e.BuyerId == buyerId &&
                        (e.Status == EscrowStatus.Pending || e.Status == EscrowStatus.TransferNeedsReview) &&
                        (e.ListingId == listingId ||
                         e.EscrowListings.Any(x => x.ListingId == listingId) ||
                         (e.BundleId != null && _db.ResaleListings.Any(l => l.Id == listingId && l.BundleId == e.BundleId))))
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(ct);

        try
        {
            // Organizer is the source of truth and provides its own durable
            // idempotency record. Calling it directly avoids requiring the
            // original Core workflow session to still exist.
            var request = new TransferOwnershipRequest
            {
                Operation = new OperationContext
                {
                    // Stable across webhook/reconciliation retries so the
                    // Organizer returns the original transfer result instead
                    // of attempting a second ownership mutation.
                    OperationId = escrowId.HasValue
                        ? TransferOperationIds.ForOrder(listingId, buyerId, escrowId.Value)
                        : TransferOperationIds.Legacy(listingId, buyerId),
                    VerificationId = binding.OrganizerVerificationId,
                    RequesterRef = binding.SellerId.ToString("D")
                },
                LockId = binding.OrganizerLockId,
                ExpectedLockGeneration = checked((ulong)binding.OrganizerLockGeneration.Value),
                NewOwnerRef = buyerId.ToString("D"),
                NewOwnerEmail = buyerEmail,
                NewOwnerName = buyerName,
                NewOwnerPhone = buyerPhone ?? string.Empty
            };

            return await _gateway.TransferOwnership(request, ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return new TransferOwnershipResponse();
        }
    }


    /// <summary>
    /// Sang tên vé chính chủ từ Seller sang Buyer qua gRPC với 100% Rollback Protection.
    /// Nếu gRPC đứt kết nối hoặc lỗi, tự động rollback toàn bộ DB transaction không để treo tiền.
    /// </summary>
    public async Task<TransferOwnershipResponse> TransferOwnership(
        string seller,
        string verificationId,
        string lockId,
        ulong expectedLockGeneration,
        string buyerRef,
        string buyerEmail,
        string buyerName,
        string? buyerPhone,
        CancellationToken ct)
    {
        ValidateUuid(seller);
        ValidateUuid(verificationId);
        ValidateUuid(lockId);
        ValidateUuid(buyerRef);

        if (string.IsNullOrWhiteSpace(buyerEmail) || string.IsNullOrWhiteSpace(buyerName))
        {
            throw Error("INVALID_BUYER_INFO", 400);
        }

        return await Transaction(async () =>
        {
            var s = await Owned(seller, verificationId, ct);
            var opId = Guid.NewGuid().ToString("D");
            var op = new OperationContext
            {
                OperationId = opId,
                VerificationId = s.Id,
                RequesterRef = s.Seller
            };

            var request = new TransferOwnershipRequest
            {
                Operation = op,
                LockId = lockId,
                ExpectedLockGeneration = expectedLockGeneration,
                NewOwnerRef = buyerRef ?? string.Empty,
                NewOwnerEmail = buyerEmail ?? string.Empty,
                NewOwnerName = buyerName ?? string.Empty,
                NewOwnerPhone = buyerPhone ?? string.Empty
            };

            // Call gRPC over network
            var response = await _gateway.TransferOwnership(request, ct);

            if (response.Outcome == TransferOutcome.Unspecified)
            {
                throw Error("ORGANIZER_TRANSFER_FAILED", 502);
            }

            s.State = "Transferred";
            await Put(SessionKey(s.Id), s, ct);

            return response;
        }, ct, verificationId);
    }
}
