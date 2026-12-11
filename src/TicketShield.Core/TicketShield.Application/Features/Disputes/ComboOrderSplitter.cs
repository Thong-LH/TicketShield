using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Disputes;

/// <summary>
/// Tách các vé bị khiếu nại khỏi đơn combo thành một đơn con đang tranh chấp, mang đúng phần tiền của các vé đó
/// (gồm cả phí). Nhờ vậy hoàn tiền, giải ngân và màn hình Admin vẫn chạy theo từng đơn như vé thường.
/// Phải gọi trong transaction của người gọi.
/// </summary>
internal static class ComboOrderSplitter
{
    public static IReadOnlyList<string> SplitCodes(string? joined) => (joined ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <returns>Đơn con, hoặc <c>null</c> khi đơn gốc không còn ở trạng thái được khiếu nại.</returns>
    public static async Task<EscrowTransaction?> TrySplitAsync(
        ITicketShieldDbContext db,
        EscrowTransaction order,
        IReadOnlyCollection<string> disputedCodes,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var codes = SplitCodes(order.NewTicketCode);
        var qrs = SplitCodes(order.QrCodeData);
        var (listings, links) = await MatchListingsAsync(db, order, codes, ct);

        var disputed = Enumerable.Range(0, codes.Count)
            .Where(i => disputedCodes.Contains(codes[i], StringComparer.OrdinalIgnoreCase))
            .ToList();
        var kept = Enumerable.Range(0, codes.Count).Except(disputed).ToList();

        var totalPrice = listings.Sum(l => l.ResalePrice);
        var price = disputed.Sum(i => listings[i].ResalePrice);
        var (buyerFee, sellerFee) = FeesOf(order, listings, links, disputed, price, totalPrice);

        var part = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listings[disputed[0]].Id,
            BundleId = disputed.Count > 1 ? order.BundleId : null,
            BuyerId = order.BuyerId,
            SellerId = order.SellerId,
            OriginalTicketPrice = price,
            BuyerFee = buyerFee,
            SellerFee = sellerFee,
            TotalBuyerPaid = price + buyerFee,
            NetSellerPayout = price - sellerFee,
            // Mã ngân hàng là duy nhất cho mỗi lần chuyển khoản nên chỉ đơn gốc giữ. Đuôi "-n" làm mã này không khớp
            // khuôn TSXXXXXXXX của SePay, nên webhook không bao giờ nhầm sang đơn con.
            PaymentReference = await NextPartReferenceAsync(db, order.PaymentReference, ct),
            BankTransactionReference = null,
            Status = EscrowStatus.Disputed,
            InSettlementBuffer = false,
            UnlockAt = order.UnlockAt,
            TransferredAt = order.TransferredAt,
            DisputeDeadline = order.DisputeDeadline,
            RecipientName = order.RecipientName,
            RecipientEmail = order.RecipientEmail,
            RecipientIdCard = order.RecipientIdCard,
            RecipientPhone = order.RecipientPhone,
            NewTicketCode = Pick(codes, disputed),
            QrCodeData = Pick(qrs, disputed),
            CreatedAt = order.CreatedAt,
            UpdatedAt = now
        };

        // Chỉ tách khi đơn gốc còn giữ tiền và chưa ai tách trước. Cùng điều kiện Locked với lúc giải ngân
        // nên hai bên chỉ một bên thắng.
        var keptBundleId = kept.Count > 1 ? order.BundleId : null;
        var keptListingId = kept.Any(i => listings[i].Id == order.ListingId) ? order.ListingId : listings[kept[0]].Id;
        var keptCodes = Pick(codes, kept);
        var keptQrs = Pick(qrs, kept);
        var updated = await db.EscrowTransactions
            .Where(row => row.Id == order.Id && row.Status == EscrowStatus.Locked && !row.DisputeWaived
                && row.NewTicketCode == order.NewTicketCode)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ListingId, keptListingId)
                .SetProperty(row => row.BundleId, keptBundleId)
                .SetProperty(row => row.OriginalTicketPrice, order.OriginalTicketPrice - part.OriginalTicketPrice)
                .SetProperty(row => row.BuyerFee, order.BuyerFee - part.BuyerFee)
                .SetProperty(row => row.SellerFee, order.SellerFee - part.SellerFee)
                .SetProperty(row => row.TotalBuyerPaid, order.TotalBuyerPaid - part.TotalBuyerPaid)
                .SetProperty(row => row.NetSellerPayout, order.NetSellerPayout - part.NetSellerPayout)
                .SetProperty(row => row.NewTicketCode, keptCodes)
                .SetProperty(row => row.QrCodeData, keptQrs)
                .SetProperty(row => row.UpdatedAt, now), ct);
        if (updated != 1)
        {
            return null;
        }

        db.EscrowTransactions.Add(part);
        await db.SaveChangesAsync(ct);

        var movedListingIds = disputed.Select(i => listings[i].Id).ToList();
        await db.EscrowTransactionListings
            .Where(link => link.EscrowId == order.Id && movedListingIds.Contains(link.ListingId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.EscrowId, part.Id), ct);

        return part;
    }

    /// <summary>
    /// A7 / BR-D08: the fees the buyer and seller actually had for the reported tickets, as stored on the
    /// order's link rows when the order was made (each ticket has its own minimum fee). Orders whose links
    /// do not carry fees adding up to the order's fees fall back to a share by price.
    /// </summary>
    private static (decimal BuyerFee, decimal SellerFee) FeesOf(
        EscrowTransaction order,
        IReadOnlyList<ResaleListing> listings,
        IReadOnlyList<EscrowTransactionListing> links,
        IReadOnlyList<int> disputed,
        decimal price,
        decimal totalPrice)
    {
        var byListing = links.ToDictionary(link => link.ListingId);
        var stored = listings.All(l => byListing.TryGetValue(l.Id, out var link) && link.BuyerFee != null && link.SellerFee != null)
            && links.Sum(link => link.BuyerFee ?? 0m) == order.BuyerFee
            && links.Sum(link => link.SellerFee ?? 0m) == order.SellerFee;
        if (stored)
        {
            return (disputed.Sum(i => byListing[listings[i].Id].BuyerFee!.Value),
                disputed.Sum(i => byListing[listings[i].Id].SellerFee!.Value));
        }

        return (ShareOf(order.BuyerFee, price, totalPrice), ShareOf(order.SellerFee, price, totalPrice));
    }

    /// <summary>Tin bán của từng mã vé, theo đúng thứ tự mã trong đơn.</summary>
    private static async Task<(List<ResaleListing> Listings, List<EscrowTransactionListing> Links)> MatchListingsAsync(
        ITicketShieldDbContext db, EscrowTransaction order, IReadOnlyList<string> codes, CancellationToken ct)
    {
        var links = await db.EscrowTransactionListings.AsNoTracking()
            .Include(link => link.Listing)
            .Where(link => link.EscrowId == order.Id)
            .ToListAsync(ct);
        var listings = links.Select(link => link.Listing).ToList();
        var soldTicketIds = await db.Tickets.AsNoTracking()
            .Where(t => codes.Contains(t.TicketCode) && t.PreviousTicketId != null)
            .ToDictionaryAsync(t => t.TicketCode, t => t.PreviousTicketId!.Value, ct);

        var matched = codes
            .Select(code => soldTicketIds.TryGetValue(code, out var soldTicketId)
                ? listings.FirstOrDefault(l => l.TicketId == soldTicketId)
                : null)
            .OfType<ResaleListing>()
            .ToList();
        if (matched.Count != codes.Count || listings.Count != codes.Count || matched.Sum(l => l.ResalePrice) <= 0)
        {
            throw new BusinessRuleViolationException(
                "The tickets of this order cannot be reported separately. Please report the whole order.");
        }

        return (matched, links);
    }

    private static async Task<string?> NextPartReferenceAsync(ITicketShieldDbContext db, string? reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var prefix = reference + "-";
        var existing = await db.EscrowTransactions.CountAsync(
            e => e.PaymentReference != null && e.PaymentReference.StartsWith(prefix), ct);
        return prefix + (existing + 1);
    }

    private static decimal ShareOf(decimal amount, decimal price, decimal totalPrice) =>
        Math.Round(amount * price / totalPrice, MidpointRounding.AwayFromZero);

    private static string? Pick(IReadOnlyList<string> values, IEnumerable<int> indexes)
    {
        var picked = indexes.Where(i => i < values.Count).Select(i => values[i]).ToList();
        return picked.Count > 0 ? string.Join(",", picked) : null;
    }
}
