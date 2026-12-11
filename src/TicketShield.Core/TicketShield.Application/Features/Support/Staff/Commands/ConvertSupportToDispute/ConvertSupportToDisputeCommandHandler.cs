using System.Net;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.ConvertSupportToDispute;

public sealed class ConvertSupportToDisputeCommandHandler(
    ITicketShieldDbContext db,
    IStorageService supportStorage,
    IDisputeEvidenceFileStore evidenceStore,
    ICurrentUserService? currentUser = null,
    IEmailService? emailService = null,
    TimeProvider? clock = null)
    : IRequestHandler<ConvertSupportToDisputeCommand, ApiResponse<ConvertSupportToDisputeResponse>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<ConvertSupportToDisputeResponse>> Handle(
        ConvertSupportToDisputeCommand request,
        CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty) throw new UnauthorizedException("Staff sign-in required.");

        var isModeratorOrAdmin = string.Equals(currentUser?.Role, "Admin", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(currentUser?.Role, "Moderator", StringComparison.OrdinalIgnoreCase);
        if (!isModeratorOrAdmin)
        {
            throw new ForbiddenAccessException("Only Moderator or Admin can convert a support request into a Dispute.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new BusinessRuleViolationException("A mandatory reason is required to convert to a Dispute.");
        }

        var entity = await db.SupportRequests
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        if (!entity.BuyerConfirmedDisputeConvert)
        {
            throw new BusinessRuleViolationException("Buyer confirmation is required before staff can open a Dispute on their behalf.");
        }

        if (!entity.RelatedEscrowId.HasValue)
        {
            throw new BusinessRuleViolationException("Support request is not linked to an escrow order.");
        }

        var escrow = await db.EscrowTransactions.AsNoTracking()
            .Include(e => e.Buyer)
            .Include(e => e.Seller)
            .FirstOrDefaultAsync(e => e.Id == entity.RelatedEscrowId.Value, cancellationToken)
            ?? throw new NotFoundException("Escrow transaction", entity.RelatedEscrowId.Value);

        if (escrow.BuyerId != entity.UserId)
        {
            throw new BusinessRuleViolationException("Only the buyer's support request can be converted into a Dispute.");
        }

        var existingDispute = await db.Disputes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.EscrowId == escrow.Id, cancellationToken);
        if (existingDispute is not null)
        {
            throw new BusinessRuleViolationException($"Order already has Dispute {existingDispute.DisputeCode}.");
        }

        var now = _clock.GetUtcNow();
        var disputeId = Guid.NewGuid();
        var disputeCode = $"DP-{disputeId.ToString("N")[..8].ToUpperInvariant()}";

        var attachments = await db.SupportRequestMessages.AsNoTracking()
            .Where(m => m.SupportRequestId == entity.Id && m.SenderId == entity.UserId
                && m.SenderRole == "Customer" && !m.IsInternal && m.AttachmentUrl != null)
            .Select(m => m.AttachmentUrl)
            .ToListAsync(cancellationToken);
        var images = attachments.Prepend(entity.AttachmentUrl).SelectMany(ParseAttachments).Distinct(StringComparer.Ordinal);
        var savedKeys = new List<string>();
        var committing = false;
        try
        {
            // Do remote I/O before taking the escrow lock. Only private evidence keys enter the dispute.
            foreach (var image in images)
            {
                var (content, extension) = await supportStorage.ReadSupportImageAsync(image, cancellationToken);
                savedKeys.Add(await evidenceStore.SaveAsync(content, extension, cancellationToken));
            }

            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            int frozen;
            if (db.Database.IsRelational())
            {
                frozen = await db.EscrowTransactions
                    .Where(e => e.Id == escrow.Id && e.Status == EscrowStatus.Locked && !e.DisputeWaived)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(e => e.Status, EscrowStatus.Disputed)
                        .SetProperty(e => e.InSettlementBuffer, false)
                        .SetProperty(e => e.UpdatedAt, now), cancellationToken);
            }
            else
            {
                var tracked = await db.EscrowTransactions
                    .FirstOrDefaultAsync(e => e.Id == escrow.Id && e.Status == EscrowStatus.Locked && !e.DisputeWaived, cancellationToken);
                if (tracked is not null)
                {
                    tracked.Status = EscrowStatus.Disputed;
                    tracked.InSettlementBuffer = false;
                    tracked.UpdatedAt = now;
                    frozen = 1;
                }
                else
                {
                    frozen = 0;
                }
            }

            if (frozen == 0)
            {
                throw new BusinessRuleViolationException("Protection window expired or settlement has already started; cannot convert to Dispute.");
            }

            var dispute = new Dispute
            {
                Id = disputeId,
                EscrowId = escrow.Id,
                BuyerId = escrow.BuyerId,
                DisputeCode = disputeCode,
                ReasonCode = DisputeReasonCode.TicketInvalid,
                Description = $"[Converted from {entity.Code}] {request.Reason.Trim()}",
                Status = DisputeStatus.Open,
                OpenedByStaffId = staffId,
                OpenedOnBehalf = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Disputes.Add(dispute);
            foreach (var key in savedKeys)
            {
                db.DisputeEvidences.Add(new DisputeEvidence
                {
                    DisputeId = disputeId,
                    UploaderId = entity.UserId,
                    FileUrl = key,
                    Description = $"From support request {entity.Code}",
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            db.OutboxMessages.Add(new OutboxMessage
            {
                EventType = nameof(DisputeHarvestRequested),
                Payload = JsonSerializer.Serialize(new DisputeHarvestRequested { DisputeId = disputeId }),
                CreatedAt = now,
                UpdatedAt = now
            });

            var audit = entity.LinkConvertedDispute(staffId, disputeId, disputeCode, request.Reason, now);
            db.SupportRequestMessages.Add(audit);

            await db.SaveChangesAsync(cancellationToken);
            committing = true;
            await tx.CommitAsync(cancellationToken);
        }
        // If commit acknowledgement is lost the rows may already exist. Preserve their files in that case.
        catch when (!committing)
        {
            foreach (var key in savedKeys)
                await evidenceStore.DeleteAsync(key, CancellationToken.None);
            throw;
        }

        // Notify both Buyer and Seller about formal Dispute creation
        if (emailService is not null)
        {
            var safeDispute = WebUtility.HtmlEncode(disputeCode);
            var safeSupport = WebUtility.HtmlEncode(entity.Code);
            if (!string.IsNullOrWhiteSpace(escrow.Buyer?.Email))
            {
                await emailService.SendEmailAsync(
                    escrow.Buyer.Email,
                    $"TicketShield — Dispute {disputeCode} Opened",
                    $"<p>Your support request <strong>{safeSupport}</strong> has been converted into formal Dispute <strong>{safeDispute}</strong>. Escrow funds are now frozen pending review.</p>",
                    cancellationToken);
            }
            if (!string.IsNullOrWhiteSpace(escrow.Seller?.Email))
            {
                await emailService.SendEmailAsync(
                    escrow.Seller.Email,
                    $"TicketShield — Dispute {disputeCode} Opened on Your Order",
                    $"<p>A formal Dispute (<strong>{safeDispute}</strong>) has been opened on your order. Payout is temporarily paused pending review.</p>",
                    cancellationToken);
            }
        }

        return ApiResponse<ConvertSupportToDisputeResponse>.SuccessResponse(
            new ConvertSupportToDisputeResponse(disputeId, disputeCode),
            $"Converted to Dispute {disputeCode}.");
    }

    private static IEnumerable<string> ParseAttachments(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var raw = value.Trim();
        if (!raw.StartsWith('[')) return [raw];
        try
        {
            var urls = JsonSerializer.Deserialize<string?[]>(raw) ?? [];
            return urls.Where(url => !string.IsNullOrWhiteSpace(url)).Select(url => url!.Trim());
        }
        catch (JsonException)
        {
            throw new BusinessRuleViolationException("Invalid support image attachment list.");
        }
    }
}
