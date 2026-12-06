using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.Disputes.Queries.GetDisputeEvidenceFile;
using TicketShield.Application.Features.Disputes.Queries.GetDisputes;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Disputes.OrganizerReview;

public static class OrganizerReviewStatuses
{
    public const string Pending = "PENDING";
    public const string Resolved = "RESOLVED";
    public const string RefundRecommended = "REFUND_RECOMMENDED";
    public const string Rejected = "REJECTED";

    public static bool IsValidResponse(string? value) =>
        value is Resolved or RefundRecommended or Rejected;
}

// ── 1. Admin/Moderator forwards dispute to Event Organizer ──

public class ForwardDisputeToOrganizerCommand : IRequest<ApiResponse<OrganizerDisputeItemDto>>
{
    public Guid DisputeId { get; set; }
    public string? Note { get; set; }
}

public class ForwardDisputeToOrganizerCommandHandler
    : IRequestHandler<ForwardDisputeToOrganizerCommand, ApiResponse<OrganizerDisputeItemDto>>
{
    private readonly ITicketShieldDbContext _db;
    private readonly ICurrentUserService? _currentUser;

    public ForwardDisputeToOrganizerCommandHandler(
        ITicketShieldDbContext db,
        ICurrentUserService? currentUser = null)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<ApiResponse<OrganizerDisputeItemDto>> Handle(
        ForwardDisputeToOrganizerCommand request,
        CancellationToken cancellationToken)
    {
        if (_currentUser is not { IsAuthenticated: true, UserId: { } userId } || userId == Guid.Empty)
            throw new UnauthorizedException("You must be signed in to forward disputes.");

        if (_currentUser.Role is not ("Admin" or "Cskh" or "Moderator"))
            throw new ForbiddenAccessException("You do not have permission to forward disputes to the organizer.");

        var dispute = await _db.Disputes
            .Include(d => d.Buyer)
            .Include(d => d.Evidences)
            .Include(d => d.Escrow).ThenInclude(e => e.Seller)
            .Include(d => d.Escrow).ThenInclude(e => e.Listing).ThenInclude(l => l.Event)
            .FirstOrDefaultAsync(d => d.Id == request.DisputeId, cancellationToken)
            ?? throw new NotFoundException("Dispute", request.DisputeId);

        if (dispute.Status != DisputeStatus.Open)
            throw new BusinessRuleViolationException("Only open disputes can be forwarded to the event organizer.");

        var now = DateTimeOffset.UtcNow;
        dispute.OrganizerReviewStatus = OrganizerReviewStatuses.Pending;
        dispute.OrganizerForwardedAt = now;
        dispute.OrganizerForwardNote = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        dispute.OrganizerRespondedAt = null;
        dispute.OrganizerResponseNote = null;
        dispute.UpdatedAt = now;

        await _db.SaveChangesAsync(cancellationToken);

        return ApiResponse<OrganizerDisputeItemDto>.SuccessResponse(
            OrganizerDisputeMapper.ToDto(dispute),
            "Dispute forwarded to event organizer.");
    }
}

// ── 2. Organizer Portal fetches forwarded disputes ──

public class GetOrganizerDisputesQuery : IRequest<ApiResponse<List<OrganizerDisputeItemDto>>>
{
}

public class GetOrganizerDisputesQueryHandler
    : IRequestHandler<GetOrganizerDisputesQuery, ApiResponse<List<OrganizerDisputeItemDto>>>
{
    private readonly ITicketShieldDbContext _db;

    public GetOrganizerDisputesQueryHandler(ITicketShieldDbContext db)
    {
        _db = db;
    }

    public async Task<ApiResponse<List<OrganizerDisputeItemDto>>> Handle(
        GetOrganizerDisputesQuery request,
        CancellationToken cancellationToken)
    {
        var list = await _db.Disputes
            .AsNoTracking()
            .Include(d => d.Buyer)
            .Include(d => d.Evidences)
            .Include(d => d.Escrow).ThenInclude(e => e.Seller)
            .Include(d => d.Escrow).ThenInclude(e => e.Listing).ThenInclude(l => l.Event)
            .Where(d => d.OrganizerReviewStatus != null)
            .OrderByDescending(d => d.OrganizerForwardedAt ?? d.UpdatedAt)
            .ToListAsync(cancellationToken);

        var items = list.Select(OrganizerDisputeMapper.ToDto).ToList();
        return ApiResponse<List<OrganizerDisputeItemDto>>.SuccessResponse(items);
    }
}

// ── 3. Organizer submits resolution / investigation report back to TicketShield ──

public class SubmitOrganizerDisputeResponseCommand : IRequest<ApiResponse<OrganizerDisputeItemDto>>
{
    public Guid DisputeId { get; set; }
    public string Decision { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}

public class SubmitOrganizerDisputeResponseCommandHandler
    : IRequestHandler<SubmitOrganizerDisputeResponseCommand, ApiResponse<OrganizerDisputeItemDto>>
{
    private readonly ITicketShieldDbContext _db;

    public SubmitOrganizerDisputeResponseCommandHandler(ITicketShieldDbContext db)
    {
        _db = db;
    }

    public async Task<ApiResponse<OrganizerDisputeItemDto>> Handle(
        SubmitOrganizerDisputeResponseCommand request,
        CancellationToken cancellationToken)
    {
        var normalizedDecision = (request.Decision ?? string.Empty).Trim().ToUpperInvariant();
        if (!OrganizerReviewStatuses.IsValidResponse(normalizedDecision))
            throw new BusinessRuleViolationException("Decision must be RESOLVED, REFUND_RECOMMENDED, or REJECTED.");

        var trimmedNote = (request.Note ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedNote))
            throw new BusinessRuleViolationException("Please provide a resolution note explaining your finding.");

        var dispute = await _db.Disputes
            .Include(d => d.Buyer)
            .Include(d => d.Evidences)
            .Include(d => d.Escrow).ThenInclude(e => e.Seller)
            .Include(d => d.Escrow).ThenInclude(e => e.Listing).ThenInclude(l => l.Event)
            .FirstOrDefaultAsync(d => d.Id == request.DisputeId, cancellationToken)
            ?? throw new NotFoundException("Dispute", request.DisputeId);

        if (dispute.Status != DisputeStatus.Open)
            throw new BusinessRuleViolationException("This dispute has already been closed by TicketShield.");

        if (string.IsNullOrWhiteSpace(dispute.OrganizerReviewStatus))
            throw new BusinessRuleViolationException("This dispute has not been forwarded to the event organizer.");

        var now = DateTimeOffset.UtcNow;
        dispute.OrganizerReviewStatus = normalizedDecision;
        dispute.OrganizerRespondedAt = now;
        dispute.OrganizerResponseNote = trimmedNote.Length > 1500 ? trimmedNote[..1500] : trimmedNote;
        dispute.UpdatedAt = now;

        await _db.SaveChangesAsync(cancellationToken);

        return ApiResponse<OrganizerDisputeItemDto>.SuccessResponse(
            OrganizerDisputeMapper.ToDto(dispute),
            "Organizer response recorded and sent back to TicketShield.");
    }
}

public class OrganizerDisputeItemDto
{
    public Guid DisputeId { get; set; }
    public string DisputeCode { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Resolution { get; set; }
    public DisputeReasonCode ReasonCode { get; set; }
    public string Description { get; set; } = string.Empty;
    public string EventTitle { get; set; } = string.Empty;
    public string TicketCode { get; set; } = string.Empty;
    public string BuyerName { get; set; } = string.Empty;
    public string BuyerEmail { get; set; } = string.Empty;
    public string SellerName { get; set; } = string.Empty;
    public decimal TotalBuyerPaid { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? OrganizerReviewStatus { get; set; }
    public DateTimeOffset? OrganizerForwardedAt { get; set; }
    public string? OrganizerForwardNote { get; set; }
    public DateTimeOffset? OrganizerRespondedAt { get; set; }
    public string? OrganizerResponseNote { get; set; }
    public string? AdminNotes { get; set; }
    public List<GateScan> Scans { get; set; } = new();
    public List<DisputeEvidenceDto> Evidences { get; set; } = new();
}

// ── 4. Organizer Portal fetches an evidence image for a forwarded dispute ──

public class GetOrganizerDisputeEvidenceFileQuery : IRequest<DisputeEvidenceFileResult>
{
    public Guid DisputeId { get; set; }
    public Guid EvidenceId { get; set; }
}

public class GetOrganizerDisputeEvidenceFileQueryHandler
    : IRequestHandler<GetOrganizerDisputeEvidenceFileQuery, DisputeEvidenceFileResult>
{
    private readonly ITicketShieldDbContext _db;
    private readonly IDisputeEvidenceFileStore _files;

    public GetOrganizerDisputeEvidenceFileQueryHandler(
        ITicketShieldDbContext db,
        IDisputeEvidenceFileStore files)
    {
        _db = db;
        _files = files;
    }

    public async Task<DisputeEvidenceFileResult> Handle(
        GetOrganizerDisputeEvidenceFileQuery request,
        CancellationToken cancellationToken)
    {
        var dispute = await _db.Disputes
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == request.DisputeId && row.OrganizerReviewStatus != null, cancellationToken)
            ?? throw new NotFoundException("Dispute", request.DisputeId);

        var evidence = await _db.DisputeEvidences
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == request.EvidenceId && row.DisputeId == dispute.Id, cancellationToken)
            ?? throw new NotFoundException("Dispute evidence", request.EvidenceId);

        var content = await _files.ReadAsync(evidence.FileUrl, cancellationToken)
            ?? throw new NotFoundException("Dispute evidence", request.EvidenceId);

        return new DisputeEvidenceFileResult
        {
            Content = content,
            ContentType = DisputeEvidenceImages.MediaTypeFor(evidence.FileUrl)
        };
    }
}

internal static class OrganizerDisputeMapper
{
    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static OrganizerDisputeItemDto ToDto(Domain.Entities.Dispute d)
    {
        var scans = string.IsNullOrWhiteSpace(d.GateLogSnapshot)
            ? new List<GateScan>()
            : JsonSerializer.Deserialize<List<GateScan>>(d.GateLogSnapshot, SnapshotJson) ?? new List<GateScan>();

        return new OrganizerDisputeItemDto
        {
            DisputeId = d.Id,
            DisputeCode = d.DisputeCode,
            Status = d.Status.ToString(),
            Resolution = d.Resolution?.ToString(),
            ReasonCode = d.ReasonCode,
            Description = d.Description,
            EventTitle = d.Escrow?.Listing?.Event?.Name ?? "Event",
            TicketCode = d.DisputedTicketCode ?? d.Escrow?.NewTicketCode ?? d.Escrow?.Listing?.OriginalTicketCode ?? "N/A",
            BuyerName = d.Buyer?.FullName ?? "Buyer",
            BuyerEmail = d.Buyer?.Email ?? string.Empty,
            SellerName = d.Escrow?.Seller?.FullName ?? "Seller",
            TotalBuyerPaid = d.Escrow?.TotalBuyerPaid ?? 0,
            CreatedAt = d.CreatedAt,
            OrganizerReviewStatus = d.OrganizerReviewStatus,
            OrganizerForwardedAt = d.OrganizerForwardedAt,
            OrganizerForwardNote = d.OrganizerForwardNote,
            OrganizerRespondedAt = d.OrganizerRespondedAt,
            OrganizerResponseNote = d.OrganizerResponseNote,
            AdminNotes = d.AdminNotes,
            Scans = scans,
            Evidences = (d.Evidences ?? [])
                .OrderBy(e => e.CreatedAt)
                .Select(e => new DisputeEvidenceDto
                {
                    EvidenceId = e.Id,
                    FileUrl = string.Empty,
                    CreatedAt = e.CreatedAt
                })
                .ToList(),
        };
    }
}
