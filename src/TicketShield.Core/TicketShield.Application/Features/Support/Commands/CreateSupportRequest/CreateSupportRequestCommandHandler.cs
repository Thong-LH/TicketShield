using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Commands.CreateSupportRequest;

public sealed class CreateSupportRequestCommandHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null,
    ISupportAutoClosePolicy? autoClosePolicy = null)
    : IRequestHandler<CreateSupportRequestCommand, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISupportAutoClosePolicy _autoClosePolicy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

    private static readonly SupportRequestStatus[] ActiveStatuses =
    {
        SupportRequestStatus.Open,
        SupportRequestStatus.InProgress,
        SupportRequestStatus.EscalatedToAdmin
    };

    public async Task<ApiResponse<SupportRequestDetailDto>> Handle(
        CreateSupportRequestCommand request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to open a support request.");
        }

        if (string.IsNullOrWhiteSpace(request.Subject) || request.Subject.Trim().Length > 200)
        {
            throw new BusinessRuleViolationException("Subject is required and must be at most 200 characters.");
        }

        if (string.IsNullOrWhiteSpace(request.Description) || request.Description.Trim().Length > 4000)
        {
            throw new BusinessRuleViolationException("Description is required and must be at most 4000 characters.");
        }

        var now = _clock.GetUtcNow();
        var openCount = await db.SupportRequests.AsNoTracking()
            .CountAsync(r => r.UserId == userId && ActiveStatuses.Contains(r.Status), cancellationToken);
        if (openCount >= SupportRequest.MaxOpenRequestsPerUser)
        {
            throw new BusinessRuleViolationException($"You already have {SupportRequest.MaxOpenRequestsPerUser} open support requests. Please wait for an existing request to be resolved.");
        }

        var normalizedPayRef = string.IsNullOrWhiteSpace(request.PaymentReference)
            ? null
            : request.PaymentReference.Trim().ToUpperInvariant();

        var relatedEscrowId = request.RelatedEscrowId;
        if (relatedEscrowId.HasValue)
        {
            var escrow = await db.EscrowTransactions.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == relatedEscrowId.Value, cancellationToken)
                ?? throw new NotFoundException("Escrow transaction", relatedEscrowId.Value);

            if (escrow.BuyerId != userId && escrow.SellerId != userId)
            {
                throw new ForbiddenAccessException("You do not have permission to reference this order.");
            }

            if (normalizedPayRef is null && !string.IsNullOrWhiteSpace(escrow.PaymentReference))
            {
                normalizedPayRef = escrow.PaymentReference.Trim().ToUpperInvariant();
            }
        }
        else
        {
            relatedEscrowId = await SupportOrderLookup.FindBuyerOrderByReferenceAsync(db, userId, normalizedPayRef, cancellationToken);
        }

        if (relatedEscrowId.HasValue)
        {
            var dupEscrow = await db.SupportRequests.AsNoTracking()
                .AnyAsync(r => r.UserId == userId
                            && r.Category == request.Category
                            && r.RelatedEscrowId == relatedEscrowId
                            && ActiveStatuses.Contains(r.Status), cancellationToken);
            if (dupEscrow)
            {
                throw new BusinessRuleViolationException("An open support request already exists for this order and category.");
            }
        }

        if (normalizedPayRef is not null)
        {
            var dupRef = await db.SupportRequests.AsNoTracking()
                .AnyAsync(r => r.UserId == userId
                            && r.Category == request.Category
                            && r.PaymentReference == normalizedPayRef
                            && ActiveStatuses.Contains(r.Status), cancellationToken);
            if (dupRef)
            {
                throw new BusinessRuleViolationException("An open support request already exists for this payment reference and category.");
            }
        }

        if (request.RelatedListingId.HasValue)
        {
            var listing = await db.ResaleListings.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == request.RelatedListingId.Value, cancellationToken)
                ?? throw new NotFoundException("Resale listing", request.RelatedListingId.Value);

            if (listing.SellerId != userId && !await db.EscrowTransactions.AnyAsync(
                    e => e.Id == relatedEscrowId && e.ListingId == listing.Id && e.BuyerId == userId, cancellationToken))
            {
                throw new ForbiddenAccessException("You do not have permission to reference this listing.");
            }
        }

        var user = await db.ShadowUsers.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null && !string.IsNullOrWhiteSpace(currentUser?.Email))
        {
            user = new ShadowUser
            {
                Id = userId,
                Email = currentUser.Email,
                FullName = string.IsNullOrWhiteSpace(currentUser.FullName) ? currentUser.Email : currentUser.FullName,
                Role = Enum.TryParse<UserRole>(currentUser.Role, out var parsed) ? parsed : UserRole.User,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ShadowUsers.Add(user);
        }

        var entity = new SupportRequest
        {
            Id = Guid.NewGuid(),
            Code = $"SUP-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}",
            UserId = userId,
            Category = request.Category,
            Status = SupportRequestStatus.Open,
            Subject = request.Subject.Trim(),
            Description = request.Description.Trim(),
            RelatedEscrowId = relatedEscrowId,
            RelatedListingId = request.RelatedListingId,
            RelatedVerificationId = string.IsNullOrWhiteSpace(request.RelatedVerificationId) ? null : request.RelatedVerificationId.Trim(),
            PaymentReference = normalizedPayRef,
            AttachmentUrl = string.IsNullOrWhiteSpace(request.AttachmentUrl) ? null : request.AttachmentUrl.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };

        var createdLog = new SupportRequestMessage
        {
            Id = Guid.NewGuid(),
            SupportRequestId = entity.Id,
            SenderId = userId,
            SenderRole = "System",
            Content = $"Support request {entity.Code} opened [{entity.Category}].",
            IsInternal = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        entity.Messages.Add(createdLog);

        db.SupportRequests.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestCreatedAsync(entity.Id, entity.UserId, cancellationToken);
        }

        entity.User = user!;
        var disputeEligibility = await SupportOrderLookup.EvaluateDisputeConversionAsync(
            db, entity, preloadedEscrow: null, preloadedDispute: null, cancellationToken);
        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(
                entity,
                includeInternal: false,
                now: now,
                autoClosePolicy: _autoClosePolicy,
                canApproveDisputeConversion: disputeEligibility.CanBuyerApprove,
                relatedDisputeCode: disputeEligibility.ExistingDispute?.DisputeCode),
            "Support request created successfully.");
    }
}
