using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support;

internal sealed record DisputeConversionEligibility(
    EscrowTransaction? Escrow,
    Dispute? ExistingDispute,
    bool CanBuyerApprove,
    bool CanStaffConvert,
    string? StaffDisabledReason);

internal static class SupportOrderLookup
{
    public static bool IsStaffActionableStatus(SupportRequestStatus status) =>
        status is SupportRequestStatus.Open or SupportRequestStatus.InProgress;

    public static string? GetNonActionableReason(SupportRequestStatus status) => status switch
    {
        SupportRequestStatus.EscalatedToAdmin => "Actions are read-only while pending Admin review.",
        SupportRequestStatus.Resolved or SupportRequestStatus.Closed => "Ticket is already resolved or closed.",
        _ => null
    };

    public static async Task<EscrowTransaction?> FindLinkedEscrowAsync(
        ITicketShieldDbContext db,
        SupportRequest request,
        bool includeDetails,
        CancellationToken cancellationToken)
    {
        IQueryable<EscrowTransaction> BaseQuery()
        {
            var q = db.EscrowTransactions.AsNoTracking();
            if (includeDetails)
            {
                q = q.Include(e => e.Listing).ThenInclude(l => l.Event)
                     .Include(e => e.Listing).ThenInclude(l => l.Tier)
                     .Include(e => e.Buyer)
                     .Include(e => e.PayoutTransaction)
                     .Include(e => e.Dispute);
            }
            return q;
        }

        if (request.RelatedEscrowId.HasValue)
        {
            var byId = await BaseQuery()
                .FirstOrDefaultAsync(e => e.Id == request.RelatedEscrowId.Value, cancellationToken);
            if (byId is not null && (byId.BuyerId == request.UserId || byId.SellerId == request.UserId))
            {
                return byId;
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(request.PaymentReference))
        {
            var normalizedReference = request.PaymentReference.Trim().ToUpperInvariant();
            var matches = await BaseQuery()
                .Where(e => e.PaymentReference != null
                         && e.PaymentReference.ToUpper() == normalizedReference
                         && (e.BuyerId == request.UserId || e.SellerId == request.UserId))
                .ToListAsync(cancellationToken);

            // Only auto-link unambiguously when exactly one matching order belongs to this customer.
            if (matches.Count == 1)
            {
                return matches[0];
            }
            return null;
        }

        if (request.RelatedListingId.HasValue)
        {
            var byListing = await BaseQuery()
                .Where(e => e.ListingId == request.RelatedListingId.Value
                         && (e.BuyerId == request.UserId || e.SellerId == request.UserId))
                .ToListAsync(cancellationToken);
            return byListing.OrderByDescending(e => e.CreatedAt).FirstOrDefault();
        }

        return null;
    }

    public static async Task<Guid?> FindBuyerOrderByReferenceAsync(
        ITicketShieldDbContext db,
        Guid buyerId,
        string? reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;

        var normalizedReference = reference.Trim().ToUpperInvariant();
        var ids = await db.EscrowTransactions.AsNoTracking()
            .Where(order => order.BuyerId == buyerId
                         && order.PaymentReference != null
                         && order.PaymentReference.ToUpper() == normalizedReference)
            .Select(order => order.Id)
            .ToListAsync(cancellationToken);

        return ids.Count == 1 ? ids[0] : null;
    }

    public static async Task<DisputeConversionEligibility> EvaluateDisputeConversionAsync(
        ITicketShieldDbContext db,
        SupportRequest request,
        EscrowTransaction? preloadedEscrow,
        Dispute? preloadedDispute,
        CancellationToken cancellationToken)
    {
        var escrow = preloadedEscrow ?? await FindLinkedEscrowAsync(db, request, includeDetails: false, cancellationToken);
        var dispute = preloadedDispute ?? escrow?.Dispute;
        if (dispute is null && escrow is not null)
        {
            dispute = await db.Disputes.AsNoTracking()
                .FirstOrDefaultAsync(d => d.EscrowId == escrow.Id, cancellationToken);
        }
        if (dispute is null && request.RelatedDisputeId.HasValue)
        {
            dispute = await db.Disputes.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == request.RelatedDisputeId.Value, cancellationToken);
        }

        var statusBlockedReason = GetNonActionableReason(request.Status);
        var baseEligible = statusBlockedReason is null
            && escrow is not null
            && escrow.BuyerId == request.UserId
            && !escrow.DisputeWaived
            && escrow.Status == EscrowStatus.Locked
            && dispute is null;

        var staffDisabledReason = statusBlockedReason
            ?? (escrow is null ? "No order linked to this request."
            : escrow.BuyerId != request.UserId ? "Only the buyer's support request can be converted."
            : escrow.DisputeWaived ? "Dispute protection has been waived for this order."
            : dispute is not null ? $"Dispute {dispute.DisputeCode} already exists."
            : escrow.Status != EscrowStatus.Locked ? $"Order status is {escrow.Status} (must be Locked)."
            : !request.BuyerConfirmedDisputeConvert ? "Waiting for buyer approval before converting to Dispute."
            : null);

        return new DisputeConversionEligibility(
            Escrow: escrow,
            ExistingDispute: dispute,
            CanBuyerApprove: baseEligible && !request.BuyerConfirmedDisputeConvert,
            CanStaffConvert: baseEligible && request.BuyerConfirmedDisputeConvert,
            StaffDisabledReason: staffDisabledReason);
    }

    public static async Task ConfirmDisputeConversionAsync(
        ITicketShieldDbContext db,
        SupportRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsStaffActionableStatus(request.Status))
        {
            throw new BusinessRuleViolationException(
                GetNonActionableReason(request.Status) ?? "Support request cannot approve dispute conversion in its current status.");
        }

        if (request.RelatedEscrowId.HasValue)
        {
            var rawOrder = await db.EscrowTransactions.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == request.RelatedEscrowId.Value, cancellationToken)
                ?? throw new NotFoundException("Escrow transaction", request.RelatedEscrowId.Value);

            if (rawOrder.BuyerId != request.UserId)
            {
                throw new ForbiddenAccessException("Only the buyer of this order can approve dispute conversion.");
            }
        }

        var eligibility = await EvaluateDisputeConversionAsync(db, request, null, null, cancellationToken);
        if (eligibility.Escrow is null)
        {
            throw new BusinessRuleViolationException("A buyer order is required to approve dispute conversion.");
        }

        if (eligibility.Escrow.BuyerId != request.UserId)
        {
            throw new ForbiddenAccessException("Only the buyer of this order can approve dispute conversion.");
        }

        if (eligibility.Escrow.DisputeWaived)
        {
            throw new BusinessRuleViolationException("Dispute protection has been waived for this order.");
        }

        if (eligibility.ExistingDispute is not null)
        {
            throw new BusinessRuleViolationException($"Order already has Dispute {eligibility.ExistingDispute.DisputeCode}.");
        }

        if (eligibility.Escrow.Status != EscrowStatus.Locked)
        {
            throw new BusinessRuleViolationException($"Order status is {eligibility.Escrow.Status} (must be Locked).");
        }

        request.RelatedEscrowId = eligibility.Escrow.Id;
        request.BuyerConfirmedDisputeConvert = true;
    }

    public static HashSet<string> GetValidCustomerEmailRecipients(SupportRequest request, EscrowTransaction? linkedEscrow)
    {
        var recipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.User?.Email))
        {
            recipients.Add(request.User.Email.Trim());
        }

        if (linkedEscrow is not null
            && linkedEscrow.BuyerId == request.UserId
            && !string.IsNullOrWhiteSpace(linkedEscrow.RecipientEmail))
        {
            recipients.Add(linkedEscrow.RecipientEmail.Trim());
        }

        return recipients;
    }

    public static bool IsEmailRecordLinkedToRequest(
        EmailDeliveryRecord record,
        SupportRequest request,
        EscrowTransaction? linkedEscrow)
    {
        if (!record.RelatedEntityId.HasValue)
        {
            return false;
        }

        var entityId = record.RelatedEntityId.Value;
        return entityId == request.Id || (linkedEscrow is not null && entityId == linkedEscrow.Id);
    }

    public static Task SendTrackedOrFallbackAsync(
        IEmailService emailService,
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        CancellationToken cancellationToken,
        IServiceScopeFactory? scopeFactory = null)
    {
        if (scopeFactory is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scopedEmail = scope.ServiceProvider.GetService<IEmailService>();
                    if (scopedEmail is null) return;

                    if (scopedEmail is ITrackedEmailService trackedScoped)
                    {
                        await trackedScoped.SendTrackedEmailAsync(
                            toEmail, subject, htmlBody, category, relatedEntityId, CancellationToken.None);
                    }
                    else
                    {
                        await scopedEmail.SendEmailAsync(toEmail, subject, htmlBody, CancellationToken.None);
                    }
                }
                catch
                {
                    // Handled/persisted by SmtpEmailService outbox; never crash background notification task
                }
            }, CancellationToken.None);

            return Task.CompletedTask;
        }

        if (emailService is ITrackedEmailService tracked)
        {
            return tracked.SendTrackedEmailAsync(toEmail, subject, htmlBody, category, relatedEntityId, cancellationToken);
        }

        return emailService.SendEmailAsync(toEmail, subject, htmlBody, cancellationToken);
    }
}
