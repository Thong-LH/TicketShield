using System.Security.Cryptography;
using System.Text;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.FeeSettings.Models;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;

public class HoldListingForPurchaseCommandHandler : IRequestHandler<HoldListingForPurchaseCommand, ApiResponse<HoldListingForPurchaseResponse>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;
    private readonly IResaleFeeCalculator _feeCalculator;
    private readonly IVietQrService? _vietQrService;
    private readonly IMessageSchedulerService? _messageSchedulerService;
    private readonly IPaymentRealtimeNotifier? _paymentNotifier;
    private readonly IEscrowBufferSettings? _bufferSettings;

    public HoldListingForPurchaseCommandHandler(
        ITicketShieldDbContext dbContext,
        IResaleFeeCalculator feeCalculator,
        ICurrentUserService? currentUserService = null,
        IVietQrService? vietQrService = null,
        IMessageSchedulerService? messageSchedulerService = null, IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null)
    {
        _bufferSettings = bufferSettings;
        _dbContext = dbContext;
        _feeCalculator = feeCalculator;
        _currentUserService = currentUserService;
        _vietQrService = vietQrService;
        _messageSchedulerService = messageSchedulerService;
        _paymentNotifier = paymentNotifier;
    }

    public async Task<ApiResponse<HoldListingForPurchaseResponse>> Handle(HoldListingForPurchaseCommand request, CancellationToken cancellationToken)
    {
        // 1. Authenticate Buyer from JWT
        var buyerId = _currentUserService?.UserId ?? Guid.Empty;
        if (buyerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to reserve tickets for purchase.");
        }

        var buyer = await _dbContext.ShadowUsers
            .FirstOrDefaultAsync(u => u.Id == buyerId, cancellationToken);

        if (buyer == null)
        {
            if (_currentUserService != null && !string.IsNullOrWhiteSpace(_currentUserService.Email))
            {
                var roleParsed = Enum.TryParse<UserRole>(_currentUserService.Role, out var r) ? r : UserRole.User;
                buyer = new ShadowUser
                {
                    Id = buyerId,
                    Email = _currentUserService.Email,
                    FullName = string.IsNullOrWhiteSpace(_currentUserService.FullName) ? _currentUserService.Email : _currentUserService.FullName,
                    Role = roleParsed,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                await _dbContext.ShadowUsers.AddAsync(buyer, cancellationToken);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            else
            {
                throw new UnauthorizedException("User account does not exist or has not been synced.");
            }
        }

        if (!buyer.IsActive)
        {
            throw new UnauthorizedException("Your account has been deactivated.");
        }

        // 2. Route bundle listings before opening the single-listing transaction.
        // Bundle hold opens its own bundle-scoped advisory lock below; nesting EF transactions
        // on PostgreSQL causes a 500 before the checkout QR can be generated.
        var routingListing = await _dbContext.ResaleListings
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == request.ListingId, cancellationToken);

        if (routingListing == null)
        {
            throw new NotFoundException("Ticket listing", request.ListingId);
        }

        var isBundle = routingListing.BundleId != null || routingListing.BundleTotalTickets >= 2;
        if (isBundle)
        {
            return await HandleBundleHoldAsync(routingListing, buyer, request, cancellationToken);
        }

        // 3. Concurrency Control: Acquire PostgreSQL transaction advisory lock hashed by ListingId for single listing
        await using var tx = await _dbContext.BeginAdvisoryLockTransactionAsync(ComputeLockKey(request.ListingId), cancellationToken);

        try
        {
            // 3.1 Fetch Resale Listing FRESH inside the locked transaction to guarantee we inspect fresh state
            var listing = await _dbContext.ResaleListings
                .Include(l => l.EscrowTransactions)
                .Include(l => l.Event)
                .FirstOrDefaultAsync(l => l.Id == request.ListingId, cancellationToken);

            if (listing == null)
            {
                throw new NotFoundException("Ticket listing", request.ListingId);
            }

            // 4. Business Rule Validation: Buyer cannot be Seller (BE-CORE-3.1.6)
            if (listing.SellerId == buyerId)
            {
                throw new BadRequestException("You cannot purchase your own ticket.");
            }

            // D8: a suspended seller's tickets cannot be bought, even if a listing slipped through.
            if (await _dbContext.ShadowUsers.AnyAsync(u => u.Id == listing.SellerId && !u.IsActive, cancellationToken))
            {
                throw new BusinessRuleViolationException("This ticket is no longer for sale.");
            }

            // Ensure Seller exists in ShadowUsers table to prevent FK violations
            await EnsureUserExistsInShadowUsersAsync(listing.SellerId, cancellationToken);

            // 5. Validate Private Access Token if listing is private
            if (listing.IsPrivate)
            {
                if (string.IsNullOrWhiteSpace(request.PrivateAccessToken) || listing.PrivateAccessToken != request.PrivateAccessToken)
                {
                    throw new ForbiddenAccessException("Invalid or missing private access token.");
                }
            }

            // 6. Validate Listing Status & Active 10-Minute Lock
            var now = DateTimeOffset.UtcNow;
            if (listing.ListingStatus == ListingStatus.Sold ||
                listing.ListingStatus == ListingStatus.Cancelled ||
                listing.ListingStatus == ListingStatus.Expired)
            {
                throw new BusinessRuleViolationException($"This ticket is currently in '{listing.ListingStatus}' status and cannot be purchased.");
            }

            // BR-L04: Enforce Event Resale Deadline — chặn nếu sự kiện cận giờ (< 2h) hoặc đã qua
            var eventStartAt = listing.Event?.EventStartAt;
            var cutoff = await ResaleCutoff.GetAsync(_bufferSettings, cancellationToken);
            if (ResaleCutoff.IsPast(eventStartAt, cutoff, now))
            {
                throw new BusinessRuleViolationException(
                    $"Cannot purchase ticket. The event starts at {eventStartAt!.Value:dd/MM/yyyy HH:mm} UTC and the purchase deadline has passed ({ResaleCutoff.Describe(cutoff)} before event start).");
            }

            // BE-12.1.6: Chặn đặt mua mới nếu vé có Escrow đang đối soát hoặc đã khóa thanh toán
            var hasBlockingEscrow = await _dbContext.EscrowTransactionListings
                .AnyAsync(etl => etl.ListingId == listing.Id &&
                                 (etl.Escrow.Status == EscrowStatus.TransferNeedsReview || etl.Escrow.Status == EscrowStatus.Locked), cancellationToken)
                || listing.EscrowTransactions
                    .Any(e => e.Status == EscrowStatus.TransferNeedsReview || e.Status == EscrowStatus.Locked);
            if (hasBlockingEscrow)
            {
                throw new BusinessRuleViolationException("This ticket is currently undergoing payment processing or reconciliation and cannot be purchased.");
            }

            var activePendingEscrow = listing.EscrowTransactions
                .Where(e => e.Status == EscrowStatus.Pending && e.UnlockAt.HasValue && e.UnlockAt.Value > now)
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefault();

            if (listing.ListingStatus == ListingStatus.Transacting)
            {
                if (activePendingEscrow != null && activePendingEscrow.BuyerId != buyerId)
                {
                    throw new BusinessRuleViolationException("This ticket is currently reserved by another buyer. Please try again later.");
                }
            }

            // 7.-8. Same buyer coming back to an open hold: it is an extension of that order. Its amount and payment
            // code stay exactly as they were (D2), so a transfer already sent for it still matches.
            var renewing = activePendingEscrow != null && activePendingEscrow.BuyerId == buyerId;
            var maxExtensions = await MaxHoldExtensionsAsync(cancellationToken);
            ResaleFeeCalculationResult? feeResult = renewing
                ? null
                : await _feeCalculator.CalculateFeeAsync(listing.ResalePrice, listing.IsPrivate, listing.EventId, cancellationToken);
            string paymentReference = renewing && !string.IsNullOrWhiteSpace(activePendingEscrow!.PaymentReference)
                ? activePendingEscrow.PaymentReference
                : await GenerateUniquePaymentReferenceAsync(cancellationToken);

            // 10. Update Listing Status & Create / Renew EscrowTransaction
            var unlockAt = now.AddMinutes(10);
            listing.ListingStatus = ListingStatus.Transacting;

            EscrowTransaction escrow;
            var extended = false;
            if (renewing)
            {
                // Same buyer extending their open hold, at most Hold_MaxExtensions times; after that the hold
                // simply keeps its own end time.
                escrow = activePendingEscrow!;
                if (escrow.HoldExtensionCount < maxExtensions)
                {
                    extended = true;
                    escrow.HoldExtensionCount++;
                    escrow.UnlockAt = unlockAt;
                }
                else
                {
                    unlockAt = escrow.UnlockAt!.Value;
                }
                ApplyRecipientOnRenewal(escrow, request, buyer);
            }
            else
            {
                // Always create a NEW independent EscrowTransaction for new hold attempts.
                // Preserves historical records (especially RefundQueued, Cancelled, Expired) intact.
                escrow = new EscrowTransaction
                {
                    Id = Guid.NewGuid(),
                    ListingId = listing.Id,
                    BuyerId = buyerId,
                    SellerId = listing.SellerId,
                    OriginalTicketPrice = listing.ResalePrice,
                    BuyerFee = feeResult!.BuyerFee,
                    SellerFee = feeResult.SellerFee,
                    TotalBuyerPaid = feeResult.TotalBuyerPaid,
                    NetSellerPayout = feeResult.NetSellerPayout,
                    PaymentReference = paymentReference,
                    Status = EscrowStatus.Pending,
                    UnlockAt = unlockAt,
                    RecipientName = ResolveRecipientValue(request.RecipientName, buyer.FullName),
                    RecipientEmail = ResolveRecipientValue(request.RecipientEmail, buyer.Email),
                    RecipientIdCard = NullIfBlank(request.RecipientIdCard),
                    RecipientPhone = ResolveRecipientValue(request.RecipientPhone, buyer.PhoneNumber)
                };
                _dbContext.EscrowTransactions.Add(escrow);
                _dbContext.EscrowTransactionListings.Add(new EscrowTransactionListing
                {
                    Id = Guid.NewGuid(),
                    EscrowId = escrow.Id,
                    ListingId = listing.Id,
                    BuyerFee = escrow.BuyerFee,
                    SellerFee = escrow.SellerFee
                });
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }

            // 9. VietQR for the order's own stored amount (BE-CORE-3.1.2, D2).
            var vietQrResult = _vietQrService?.GenerateSystemQuickLink(escrow.TotalBuyerPaid, paymentReference);

            if (_messageSchedulerService != null)
            {
                await _messageSchedulerService.ScheduleHoldExpiryAsync(escrow.Id, listing.Id, unlockAt, cancellationToken);
            }
            if (_paymentNotifier != null) await _paymentNotifier.NotifyMarketplaceListingChangedAsync(new { listingId = listing.Id }, cancellationToken);

            var response = new HoldListingForPurchaseResponse
            {
                EscrowId = escrow.Id,
                ListingId = listing.Id,
                ListingStatus = listing.ListingStatus.ToString(),
                PaymentReference = paymentReference,
                QrImageUrl = vietQrResult?.QrImageUrl ?? string.Empty,
                QuickLinkUrl = vietQrResult?.QuickLinkUrl ?? string.Empty,
                BankBin = vietQrResult?.BankBin ?? string.Empty,
                AccountNumber = vietQrResult?.AccountNumber ?? string.Empty,
                AccountName = vietQrResult?.AccountName ?? string.Empty,
                ResalePrice = escrow.OriginalTicketPrice,
                BuyerFee = escrow.BuyerFee,
                SellerFee = escrow.SellerFee,
                TotalBuyerPaid = escrow.TotalBuyerPaid,
                NetSellerPayout = escrow.NetSellerPayout,
                UnlockAt = unlockAt,
                HoldDurationSeconds = (int)Math.Max(0, (unlockAt - DateTimeOffset.UtcNow).TotalSeconds),
                HoldExtensionCount = escrow.HoldExtensionCount,
                MaxHoldExtensions = maxExtensions,
                IsRenewal = renewing,
                HoldExtended = extended,
                ServerNow = now
            };

            return ApiResponse<HoldListingForPurchaseResponse>.SuccessResponse(
                response,
                HoldMessage(renewing, extended, escrow.HoldExtensionCount, maxExtensions,
                    "Ticket reserved successfully! Please complete payment within 10 minutes."));
        }
        catch
        {
            if (tx != null)
            {
                await tx.RollbackAsync(cancellationToken);
            }
            throw;
        }
    }


    /// <summary>D2: admin setting Hold_MaxExtensions (default 1): how often a buyer may extend one payment hold.</summary>
    public const string MaxHoldExtensionsKey = "Hold_MaxExtensions";
    public const int DefaultMaxHoldExtensions = 1;

    /// <summary>
    /// TC-PAY-15: the message for a hold call. A buyer coming back to their own open hold is told whether it
    /// was extended or had already used its extensions; the amount and payment code never change.
    /// </summary>
    internal static string HoldMessage(bool renewing, bool extended, int count, int max, string firstHoldMessage)
    {
        if (!renewing) return firstHoldMessage;
        if (extended)
        {
            return $"Hold extended ({count} of {max}). The amount and payment code stay the same." +
                   (count >= max ? " It cannot be extended again." : string.Empty);
        }
        return "This hold cannot be extended any more. The amount and payment code stay the same.";
    }

    private async Task<int> MaxHoldExtensionsAsync(CancellationToken cancellationToken)
    {
        var value = await _dbContext.SystemSettings.AsNoTracking()
            .Where(s => s.SettingKey == MaxHoldExtensionsKey)
            .Select(s => s.SettingValue)
            .FirstOrDefaultAsync(cancellationToken);
        return int.TryParse(value, out var max) && max >= 0 ? max : DefaultMaxHoldExtensions;
    }

    private static long ComputeLockKey(Guid listingId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ts:hold:listing:" + listingId));
        return BitConverter.ToInt64(hash, 0);
    }

    private async Task<string> GenerateUniquePaymentReferenceAsync(CancellationToken cancellationToken)
    {
        const string chars = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ"; // Clear alphanumeric chars
        string code;
        bool exists;
        const int maxAttempts = 20;
        int attempts = 0;

        do
        {
            var randomBytes = new byte[8];
            RandomNumberGenerator.Fill(randomBytes);
            var charArray = new char[8];
            for (int i = 0; i < 8; i++)
            {
                charArray[i] = chars[randomBytes[i] % chars.Length];
            }

            code = "TS" + new string(charArray);
            // D14: a code is never reused, also not one a bank transfer already mentioned.
            exists = await _dbContext.EscrowTransactions.AnyAsync(e => e.PaymentReference == code, cancellationToken) ||
                     await _dbContext.IncomingTransfers.AnyAsync(t => t.PaymentReference == code, cancellationToken);
            attempts++;
        }
        while (exists && attempts < maxAttempts);

        if (exists)
        {
            // 32^8 codes: twenty misses in a row means something is wrong. Never fall back to a guessable code.
            throw new InvalidOperationException("Could not generate a unique payment code.");
        }

        return code;
    }

    /// <summary>
    /// Atomically reserves the selected tickets and records them on one order.
    /// </summary>
    private async Task<ApiResponse<HoldListingForPurchaseResponse>> HandleBundleHoldAsync(
        ResaleListing anchorListing,
        ShadowUser buyer,
        HoldListingForPurchaseCommand request,
        CancellationToken cancellationToken)
    {
        var buyerId = buyer.Id;
        var bundleId = anchorListing.BundleId ?? anchorListing.Id;

        // Ensure Seller exists in ShadowUsers table to prevent FK violations
        await EnsureUserExistsInShadowUsersAsync(anchorListing.SellerId, cancellationToken);

        // 1. Concurrency Control: Acquire advisory lock by BundleId BEFORE querying and validating
        await using var bundleTx = await _dbContext.BeginAdvisoryLockTransactionAsync(ComputeBundleLockKey(bundleId), cancellationToken);

        try
        {
            // 2. Query all listings in the bundle fresh inside the locked transaction
            var bundleListings = await _dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => (anchorListing.BundleId != null && l.BundleId == anchorListing.BundleId) || l.Id == anchorListing.Id)
                .OrderBy(l => l.CreatedAt)
                .ThenBy(l => l.Id)
                .ToListAsync(cancellationToken);

            // Chỉ tính giá và cấp vé trên danh sách listing THẬT của gói.
            // BundleTotalTickets khai trong listing không được phép vượt quá số listing thật,
            // tránh tình trạng "1 vé thật nhưng tính tiền N vé" hoặc sinh mã vé giả.
            if (bundleListings.Count < 2 || bundleListings.Count > ResaleListing.MaxBundleTickets)
            {
                throw new BusinessRuleViolationException(
                    $"Invalid ticket bundle (requires 2 to {ResaleListing.MaxBundleTickets} tickets, found {bundleListings.Count} tickets).");
            }

            var claimedTotal = anchorListing.BundleTotalTickets;
            if (claimedTotal != bundleListings.Count)
            {
                throw new BusinessRuleViolationException(
                    $"Invalid ticket bundle: claimed {claimedTotal} tickets but system found {bundleListings.Count} actual tickets. Please try again.");
            }

            var effectiveBundleTotal = bundleListings.Count;

            var now = DateTimeOffset.UtcNow;
            var allBundleIds = bundleListings.Select(l => l.Id).ToList();
            var otherBuyerHeldIds = await BundleHoldScope.GetOtherBuyerHeldListingIdsAsync(
                _dbContext, allBundleIds, buyerId, now, cancellationToken);

            // 2.1 Determine selected listings to hold
            List<ResaleListing> selectedListings;

            if (request.SelectedListingIds != null && request.SelectedListingIds.Count > 0)
            {
                if (request.SelectedListingIds.Distinct().Count() != request.SelectedListingIds.Count)
                {
                    throw new BusinessRuleViolationException("Selected tickets list contains duplicate IDs.");
                }

                var bundleMap = bundleListings.ToDictionary(l => l.Id);
                var invalidIds = request.SelectedListingIds.Where(id => !bundleMap.ContainsKey(id)).ToList();
                if (invalidIds.Count > 0)
                {
                    throw new BusinessRuleViolationException(
                        $"Selected tickets list contains tickets not belonging to this bundle (ListingId: {string.Join(", ", invalidIds)}).");
                }

                if (anchorListing.IsBundleAllOrNothing && request.SelectedListingIds.Count != bundleListings.Count)
                {
                    throw new BusinessRuleViolationException(
                        $"This bundle requires purchasing the entire bundle ({bundleListings.Count} tickets). Individual ticket selection is not allowed.");
                }

                selectedListings = request.SelectedListingIds.Select(id => bundleMap[id]).ToList();
            }
            else
            {
                if (!anchorListing.IsBundleAllOrNothing)
                {
                    if (request.BuyAsBundle == true)
                    {
                        selectedListings = bundleListings
                            .Where(l => (l.ListingStatus == ListingStatus.Verified ||
                                         (l.ListingStatus == ListingStatus.Transacting && !otherBuyerHeldIds.Contains(l.Id))) &&
                                        !otherBuyerHeldIds.Contains(l.Id))
                            .ToList();

                        if (selectedListings.Count == 0)
                        {
                            throw new BusinessRuleViolationException("No available tickets remaining in this bundle to purchase.");
                        }
                    }
                    else
                    {
                        var trackedAnchor = bundleListings.FirstOrDefault(l => l.Id == anchorListing.Id) ?? anchorListing;
                        selectedListings = new List<ResaleListing> { trackedAnchor };
                    }
                }
                else
                {
                    selectedListings = bundleListings;
                }
            }

            // BE-12.1.6: Chặn đặt mua mới nếu vé người mua đang chọn nằm trong Escrow đang đối soát hoặc đã khóa thanh toán
            var selectedListingIds = selectedListings.Select(s => s.Id).ToList();
            var hasBlockingSelectedEscrow = await BundleHoldScope.OrdersForListings(_dbContext, selectedListingIds)
                .AnyAsync(e => e.Status == EscrowStatus.TransferNeedsReview || e.Status == EscrowStatus.Locked, cancellationToken);

            if (hasBlockingSelectedEscrow)
            {
                throw new BusinessRuleViolationException("This ticket is currently undergoing payment processing or reconciliation and cannot be purchased.");
            }

            // 3. Per-listing validation
            if (anchorListing.IsBundleAllOrNothing)
            {
                var otherActiveBundleHold = await _dbContext.EscrowTransactions
                    .AnyAsync(e => e.BundleId == bundleId &&
                                   e.Status == EscrowStatus.Pending &&
                                   e.UnlockAt.HasValue &&
                                   e.UnlockAt.Value > now &&
                                   e.BuyerId != buyerId,
                        cancellationToken);
                if (otherActiveBundleHold)
                {
                    throw new BusinessRuleViolationException(
                        "This ticket bundle is currently reserved by another buyer. Please try again later.");
                }
            }
            if (selectedListingIds.Any(otherBuyerHeldIds.Contains))
            {
                throw new BusinessRuleViolationException(
                    "One or more selected tickets in this bundle are currently reserved by another buyer. Please select different tickets.");
            }

            if (bundleListings.Any(l => l.SellerId == buyerId))
            {
                throw new BadRequestException("You cannot purchase your own ticket.");
            }

            // D8: a suspended seller's tickets cannot be bought.
            var bundleSellerIds = bundleListings.Select(l => l.SellerId).Distinct().ToList();
            if (await _dbContext.ShadowUsers.AnyAsync(u => bundleSellerIds.Contains(u.Id) && !u.IsActive, cancellationToken))
            {
                throw new BusinessRuleViolationException("This ticket is no longer for sale.");
            }

            foreach (var listing in selectedListings)
            {
                if (listing.IsPrivate)
                {
                    var isTokenValid = !string.IsNullOrWhiteSpace(request.PrivateAccessToken) &&
                                       (string.Equals(listing.PrivateAccessToken, request.PrivateAccessToken, StringComparison.OrdinalIgnoreCase) ||
                                        bundleListings.Any(b => b.IsPrivate && string.Equals(b.PrivateAccessToken, request.PrivateAccessToken, StringComparison.OrdinalIgnoreCase)));

                    if (!isTokenValid)
                    {
                        throw new ForbiddenAccessException("Invalid or missing private access token.");
                    }
                }

                if (listing.ListingStatus == ListingStatus.Sold ||
                    listing.ListingStatus == ListingStatus.Cancelled ||
                    listing.ListingStatus == ListingStatus.Expired)
                {
                    throw new BusinessRuleViolationException($"Ticket '{listing.OriginalTicketCode}' in this bundle is currently in '{listing.ListingStatus}' status and cannot be purchased.");
                }

                var eventStartAt = listing.Event?.EventStartAt;
                if (ResaleCutoff.IsPast(eventStartAt, await ResaleCutoff.GetAsync(_bufferSettings, cancellationToken), now))
                {
                    throw new BusinessRuleViolationException(
                        $"Cannot purchase ticket bundle. The event starts at {eventStartAt!.Value:dd/MM/yyyy HH:mm} UTC and the purchase deadline has passed.");
                }
            }

            if (anchorListing.IsBundleAllOrNothing)
            {
                foreach (var listing in bundleListings)
                {
                    if (listing.ListingStatus == ListingStatus.Sold ||
                        listing.ListingStatus == ListingStatus.Cancelled ||
                        listing.ListingStatus == ListingStatus.Expired)
                    {
                        throw new BusinessRuleViolationException($"Ticket '{listing.OriginalTicketCode}' in this bundle is currently in '{listing.ListingStatus}' status and cannot be purchased.");
                    }
                }
            }

            // 4. Check for existing bundle escrow (renew scenario)
            var existingBundleEscrow = await _dbContext.EscrowTransactions
                .Where(e => e.BundleId == bundleId && e.BuyerId == buyerId && e.Status == EscrowStatus.Pending
                            && e.UnlockAt.HasValue && e.UnlockAt.Value > now)
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            var isRenew = existingBundleEscrow != null;

            // 5. Calculate aggregated fees ONLY for selected listings
            var unlockAt = now.AddMinutes(10);
            decimal totalOriginalPrice = 0m;
            decimal totalBuyerFee = 0m;
            decimal totalSellerFee = 0m;
            decimal totalBuyerPaid = 0m;
            decimal totalNetSellerPayout = 0m;
            var bundleItems = new List<BundleHeldItemDto>();
            // A7: each ticket's own fees, stored on the order's link rows.
            var ticketFees = new Dictionary<Guid, (decimal BuyerFee, decimal SellerFee)>();

            foreach (var listing in selectedListings)
            {
                var feeResult = await _feeCalculator.CalculateFeeAsync(listing.ResalePrice, listing.IsPrivate, listing.EventId, cancellationToken);
                totalOriginalPrice += listing.ResalePrice;
                totalBuyerFee += feeResult.BuyerFee;
                totalSellerFee += feeResult.SellerFee;
                totalBuyerPaid += feeResult.TotalBuyerPaid;
                totalNetSellerPayout += feeResult.NetSellerPayout;
                ticketFees[listing.Id] = (feeResult.BuyerFee, feeResult.SellerFee);

                bundleItems.Add(new BundleHeldItemDto
                {
                    ListingId = listing.Id,
                    ResalePrice = listing.ResalePrice,
                    BuyerFee = feeResult.BuyerFee,
                    SellerFee = feeResult.SellerFee
                });

                listing.ListingStatus = ListingStatus.Transacting;
            }

            // Gói bán buôn (AllOrNothing) khóa toàn bộ vé còn Verified; gói bán lẻ giữ chỗ song song chỉ khóa đúng vé đã chọn
            if (anchorListing.IsBundleAllOrNothing)
            {
                foreach (var listing in bundleListings.Where(l => !selectedListings.Any(s => s.Id == l.Id)))
                {
                    if (listing.ListingStatus == ListingStatus.Verified)
                    {
                        listing.ListingStatus = ListingStatus.Transacting;
                    }
                }
            }

            // 6. Create or renew the single bundle escrow
            string paymentReference;
            EscrowTransaction escrow;

            var maxExtensions = await MaxHoldExtensionsAsync(cancellationToken);
            var extended = false;
            if (isRenew)
            {
                escrow = existingBundleEscrow!;
                // D2: an extension, at most Hold_MaxExtensions times; after that the hold keeps its own end time.
                if (escrow.HoldExtensionCount < maxExtensions)
                {
                    extended = true;
                    escrow.HoldExtensionCount++;
                    escrow.UnlockAt = unlockAt;
                }
                else
                {
                    unlockAt = escrow.UnlockAt!.Value;
                }

                var heldIds = await BundleHoldScope.ResolveEscrowListingIdsAsync(_dbContext, escrow, cancellationToken);
                if (heldIds.ToHashSet().SetEquals(selectedListingIds))
                {
                    // Same tickets: the order keeps the amount it was created with (D2).
                    totalOriginalPrice = escrow.OriginalTicketPrice;
                    totalBuyerFee = escrow.BuyerFee;
                    totalSellerFee = escrow.SellerFee;
                    totalBuyerPaid = escrow.TotalBuyerPaid;
                    totalNetSellerPayout = escrow.NetSellerPayout;
                    var keptFees = await _dbContext.EscrowTransactionListings.AsNoTracking()
                        .Where(etl => etl.EscrowId == escrow.Id && etl.BuyerFee != null && etl.SellerFee != null)
                        .ToListAsync(cancellationToken);
                    if (keptFees.Count == selectedListings.Count)
                    {
                        ticketFees = keptFees.ToDictionary(etl => etl.ListingId, etl => (etl.BuyerFee!.Value, etl.SellerFee!.Value));
                    }
                }

                escrow.ListingId = selectedListingIds[0];
                escrow.OriginalTicketPrice = totalOriginalPrice;
                escrow.BuyerFee = totalBuyerFee;
                escrow.SellerFee = totalSellerFee;
                escrow.TotalBuyerPaid = totalBuyerPaid;
                escrow.NetSellerPayout = totalNetSellerPayout;
                ApplyRecipientOnRenewal(escrow, request, buyer);
                paymentReference = escrow.PaymentReference!;

                var oldEscrowListings = await _dbContext.EscrowTransactionListings
                    .Where(etl => etl.EscrowId == escrow.Id)
                    .ToListAsync(cancellationToken);

                // Với gói bán lẻ, nếu cùng buyer đổi tập vé đang giữ thì trả các vé cũ bị bỏ chọn về Verified
                if (!anchorListing.IsBundleAllOrNothing)
                {
                    var selectedSet = selectedListingIds.ToHashSet();
                    var removedPrevIds = heldIds
                        .Where(id => !selectedSet.Contains(id) && !otherBuyerHeldIds.Contains(id))
                        .ToList();
                    foreach (var removedId in removedPrevIds)
                    {
                        var removedListing = bundleListings.FirstOrDefault(l => l.Id == removedId);
                        if (removedListing != null && removedListing.ListingStatus == ListingStatus.Transacting)
                        {
                            removedListing.ListingStatus = ListingStatus.Verified;
                        }
                    }
                }

                _dbContext.EscrowTransactionListings.RemoveRange(oldEscrowListings);

                foreach (var selected in selectedListings)
                {
                    await _dbContext.EscrowTransactionListings.AddAsync(new EscrowTransactionListing
                    {
                        Id = Guid.NewGuid(),
                        EscrowId = escrow.Id,
                        ListingId = selected.Id,
                        BuyerFee = ticketFees[selected.Id].BuyerFee,
                        SellerFee = ticketFees[selected.Id].SellerFee
                    }, cancellationToken);
                }
            }
            else
            {
                paymentReference = await GenerateUniquePaymentReferenceAsync(cancellationToken);
                escrow = new EscrowTransaction
                {
                    Id = Guid.NewGuid(),
                    ListingId = selectedListingIds[0],
                    BundleId = bundleId,
                    BuyerId = buyerId,
                    SellerId = anchorListing.SellerId,
                    OriginalTicketPrice = totalOriginalPrice,
                    BuyerFee = totalBuyerFee,
                    SellerFee = totalSellerFee,
                    TotalBuyerPaid = totalBuyerPaid,
                    NetSellerPayout = totalNetSellerPayout,
                    PaymentReference = paymentReference,
                    Status = EscrowStatus.Pending,
                    UnlockAt = unlockAt,
                    RecipientName = ResolveRecipientValue(request.RecipientName, buyer.FullName),
                    RecipientEmail = ResolveRecipientValue(request.RecipientEmail, buyer.Email),
                    RecipientIdCard = NullIfBlank(request.RecipientIdCard),
                    RecipientPhone = ResolveRecipientValue(request.RecipientPhone, buyer.PhoneNumber)
                };
                await _dbContext.EscrowTransactions.AddAsync(escrow, cancellationToken);

                foreach (var selected in selectedListings)
                {
                    await _dbContext.EscrowTransactionListings.AddAsync(new EscrowTransactionListing
                    {
                        Id = Guid.NewGuid(),
                        EscrowId = escrow.Id,
                        ListingId = selected.Id,
                        BuyerFee = ticketFees[selected.Id].BuyerFee,
                        SellerFee = ticketFees[selected.Id].SellerFee
                    }, cancellationToken);
                }
            }

            // 7. Generate VietQR for the aggregated total
            var vietQrResult = _vietQrService?.GenerateSystemQuickLink(totalBuyerPaid, paymentReference);

            await _dbContext.SaveChangesAsync(cancellationToken);

            if (bundleTx != null)
            {
                await bundleTx.CommitAsync(cancellationToken);
            }

            // 8. Schedule hold expiry
            if (_messageSchedulerService != null)
            {
                await _messageSchedulerService.ScheduleHoldExpiryAsync(escrow.Id, escrow.ListingId, unlockAt, cancellationToken);
            }
            if (_paymentNotifier != null) await _paymentNotifier.NotifyMarketplaceListingChangedAsync(new { bundleId }, cancellationToken);

            // 9. Build response
            var response = new HoldListingForPurchaseResponse
            {
                EscrowId = escrow.Id,
                ListingId = escrow.ListingId,
                ListingStatus = ListingStatus.Transacting.ToString(),
                PaymentReference = paymentReference,
                QrImageUrl = vietQrResult?.QrImageUrl ?? string.Empty,
                QuickLinkUrl = vietQrResult?.QuickLinkUrl ?? string.Empty,
                BankBin = vietQrResult?.BankBin ?? string.Empty,
                AccountNumber = vietQrResult?.AccountNumber ?? string.Empty,
                AccountName = vietQrResult?.AccountName ?? string.Empty,
                ResalePrice = totalOriginalPrice,
                BuyerFee = totalBuyerFee,
                SellerFee = totalSellerFee,
                TotalBuyerPaid = totalBuyerPaid,
                NetSellerPayout = totalNetSellerPayout,
                UnlockAt = unlockAt,
                HoldDurationSeconds = (int)Math.Max(0, (unlockAt - DateTimeOffset.UtcNow).TotalSeconds),
                HoldExtensionCount = escrow.HoldExtensionCount,
                MaxHoldExtensions = maxExtensions,
                IsRenewal = isRenew,
                HoldExtended = extended,
                ServerNow = now,
                BundleId = bundleId,
                BundleTotalTickets = selectedListings.Count,
                BundleItems = bundleItems
            };

            return ApiResponse<HoldListingForPurchaseResponse>.SuccessResponse(
                response,
                HoldMessage(isRenew, extended, escrow.HoldExtensionCount, maxExtensions,
                    $"{(selectedListings.Count > 1 ? $"Ticket bundle ({selectedListings.Count} tickets)" : "Ticket")} reserved successfully! Please complete payment within 10 minutes."));
        }
        catch
        {
            if (bundleTx != null)
            {
                await bundleTx.RollbackAsync(cancellationToken);
            }
            throw;
        }
    }

    private static long ComputeBundleLockKey(Guid bundleId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ts:hold:bundle:" + bundleId));
        return BitConverter.ToInt64(hash, 0);
    }

    private async Task EnsureUserExistsInShadowUsersAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty) return;
        var exists = await _dbContext.ShadowUsers.AnyAsync(u => u.Id == userId, cancellationToken);
        if (!exists)
        {
            var userStr = userId.ToString();
            var shortId = userStr.Length >= 8 ? userStr[..8] : userStr;
            var shadowUser = new ShadowUser
            {
                Id = userId,
                Email = $"seller_{shortId}@ticketshield.vn",
                FullName = "Ticket Seller " + shortId,
                Role = UserRole.User,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _dbContext.ShadowUsers.AddAsync(shadowUser, cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private static void ApplyRecipientOnRenewal(EscrowTransaction escrow, HoldListingForPurchaseCommand request, ShadowUser buyer)
    {
        if (!string.IsNullOrWhiteSpace(request.RecipientName)) escrow.RecipientName = request.RecipientName.Trim();
        if (!string.IsNullOrWhiteSpace(request.RecipientEmail)) escrow.RecipientEmail = request.RecipientEmail.Trim();
        if (!string.IsNullOrWhiteSpace(request.RecipientIdCard)) escrow.RecipientIdCard = request.RecipientIdCard.Trim();
        if (!string.IsNullOrWhiteSpace(request.RecipientPhone))
        {
            escrow.RecipientPhone = request.RecipientPhone.Trim();
        }
        else if (string.IsNullOrWhiteSpace(escrow.RecipientPhone))
        {
            escrow.RecipientPhone = NullIfBlank(buyer.PhoneNumber);
        }
    }

    private static string? ResolveRecipientValue(string? requested, string? fallback)
        => NullIfBlank(requested) ?? NullIfBlank(fallback);

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

