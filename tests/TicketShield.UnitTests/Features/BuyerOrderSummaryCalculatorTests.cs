using TicketShield.Application.Features.Orders.Queries.GetBuyerOrderHistory;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using Xunit;

namespace TicketShield.UnitTests.Features;

/// <summary>
/// C3 (cash-flow review 2/12): the demo buyer misses two holds, then buys a 3-ticket combo, 3 × 63,000.
/// Ticket B is reported, split into a child order "-1", then refunded.
/// </summary>
public class BuyerOrderSummaryCalculatorTests
{
    [Fact]
    public void Dispute_count_includes_open_and_closed_cases_but_not_ordinary_orders()
    {
        var summary = BuyerOrderSummaryCalculator.Compute([
            Order("TSOPEN0001", EscrowStatus.Disputed, 100m, new Dispute { Status = DisputeStatus.Open }),
            Order("TSREVIEW01", EscrowStatus.Disputed, 100m, new Dispute { Status = DisputeStatus.UnderReview }),
            Order("TSCLOSED01", EscrowStatus.Released, 100m, new Dispute { Status = DisputeStatus.Resolved }),
            Order("TSREJECT01", EscrowStatus.Released, 100m, new Dispute { Status = DisputeStatus.Rejected }),
            Order("TSNORMAL01", EscrowStatus.Released, 100m)
        ]);

        Assert.Equal(4, summary.DisputeOrdersCount);
        Assert.Equal(0, BuyerOrderSummaryCalculator.Compute([]).DisputeOrdersCount);
    }

    private static EscrowTransaction Order(string reference, EscrowStatus status, decimal paid, Dispute? dispute = null) => new()
    {
        Id = Guid.NewGuid(), PaymentReference = reference, Status = status, TotalBuyerPaid = paid, Dispute = dispute
    };

    private static List<EscrowTransaction> Demo(EscrowStatus childStatus, Dispute? dispute = null) =>
    [
        Order("TSHOLD0001", EscrowStatus.Expired, 63_000m),
        Order("TSHOLD0002", EscrowStatus.Cancelled, 63_000m),
        Order("TSCOMBO001", EscrowStatus.Locked, 126_000m),
        Order("TSCOMBO001-1", childStatus, 63_000m, dispute)
    ];

    [Fact]
    public void Disputed_ticket_still_counts_as_spent_and_the_combo_is_one_order()
    {
        var summary = BuyerOrderSummaryCalculator.Compute(Demo(EscrowStatus.Disputed));

        Assert.Equal(1, summary.TotalOrders);
        Assert.Equal(4, summary.TotalOrderEntries);
        Assert.Equal(189_000m, summary.TotalSpent);
        Assert.Equal(0m, summary.TotalRefunded);
        Assert.Equal(0m, summary.TotalRefundPending);
        Assert.Equal(1, summary.InEscrowOrdersCount);
    }

    [Fact]
    public void Approved_refund_shows_as_pending_then_as_refunded()
    {
        var dispute = new Dispute { Resolution = DisputeResolution.RefundBuyer, RefundAmount = 63_000m };

        var queued = BuyerOrderSummaryCalculator.Compute(Demo(EscrowStatus.RefundQueued, dispute));
        Assert.Equal(189_000m, queued.TotalSpent);
        Assert.Equal(63_000m, queued.TotalRefundPending);
        Assert.Equal(0m, queued.TotalRefunded);

        var refunded = BuyerOrderSummaryCalculator.Compute(Demo(EscrowStatus.Refunded, dispute));
        Assert.Equal(189_000m, refunded.TotalSpent);
        Assert.Equal(63_000m, refunded.TotalRefunded);
        Assert.Equal(0m, refunded.TotalRefundPending);
        Assert.Equal(1, refunded.TotalOrders);
    }

    [Theory]
    [InlineData(EscrowStatus.Releasing)]
    [InlineData(EscrowStatus.TransferNeedsReview)]
    [InlineData(EscrowStatus.Released)]
    public void Every_status_with_money_in_counts_as_spent(EscrowStatus status)
    {
        var summary = BuyerOrderSummaryCalculator.Compute([Order("TSPAID0001", status, 63_000m)]);

        Assert.Equal(1, summary.TotalOrders);
        Assert.Equal(63_000m, summary.TotalSpent);
    }

    [Fact]
    public void Unpaid_holds_count_nowhere()
    {
        var summary = BuyerOrderSummaryCalculator.Compute(
            [Order("TSHOLD0001", EscrowStatus.Pending, 63_000m), Order("TSHOLD0002", EscrowStatus.Expired, 63_000m)]);

        Assert.Equal(0, summary.TotalOrders);
        Assert.Equal(2, summary.TotalOrderEntries);
        Assert.Equal(0m, summary.TotalSpent);
    }

    [Fact]
    public void Only_a_dashed_child_of_a_payment_reference_is_grouped()
    {
        Assert.Equal("TSCOMBO001", BuyerOrderSummaryCalculator.OrderKey(Order("TSCOMBO001-2", EscrowStatus.Refunded, 1m)));
        Assert.Equal("PAY-REF-001", BuyerOrderSummaryCalculator.OrderKey(Order("PAY-REF-001", EscrowStatus.Released, 1m)));
    }
}
