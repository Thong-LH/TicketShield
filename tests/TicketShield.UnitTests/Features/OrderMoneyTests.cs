using TicketShield.Application.Common.Helpers;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using Xunit;

namespace TicketShield.UnitTests.Features;

/// <summary>Where the money of one order is, status by status (cash-flow review 2/12, section 4.2).</summary>
public class OrderMoneyTests
{
    [Theory]
    [InlineData(EscrowStatus.Pending)]
    [InlineData(EscrowStatus.Expired)]
    [InlineData(EscrowStatus.Cancelled)]
    public void Order_whose_money_never_arrived_counts_nowhere(EscrowStatus status)
    {
        Assert.Equal(default(OrderMoneySplit), OrderMoney.Split(Row(status, paidOut: 90_000m)));
    }

    [Theory]
    [InlineData(EscrowStatus.Locked)]
    [InlineData(EscrowStatus.Releasing)]
    [InlineData(EscrowStatus.Disputed)]
    [InlineData(EscrowStatus.RefundQueued)]
    [InlineData(EscrowStatus.TransferNeedsReview)]
    public void Open_order_holds_what_is_left_after_a_payout(EscrowStatus status)
    {
        Assert.Equal(
            new OrderMoneySplit(262_500m, 90_000m, 0m, Held: 172_500m, Revenue: 0m),
            OrderMoney.Split(Row(status, paidOut: 90_000m, approvedRefund: 157_500m)));
    }

    [Fact]
    public void Released_order_keeps_what_the_payout_left_as_revenue()
    {
        Assert.Equal(
            new OrderMoneySplit(262_500m, 225_000m, 0m, Held: 0m, Revenue: 37_500m),
            OrderMoney.Split(Row(EscrowStatus.Released, paidOut: 225_000m)));
    }

    [Theory]
    [InlineData(PayoutStatus.Pending)]
    [InlineData(PayoutStatus.Processing)]
    [InlineData(PayoutStatus.Failed)]
    public void Payout_that_did_not_go_through_pays_nothing(PayoutStatus payoutStatus)
    {
        var money = OrderMoney.Split(Row(EscrowStatus.Releasing, paidOut: 225_000m, payoutStatus: payoutStatus));

        Assert.Equal(0m, money.PaidOut);
        Assert.Equal(262_500m, money.Held);
    }

    [Fact]
    public void Refunded_order_without_an_approved_dispute_gives_everything_back()
    {
        Assert.Equal(
            new OrderMoneySplit(262_500m, 0m, 262_500m, Held: 0m, Revenue: 0m),
            OrderMoney.Split(Row(EscrowStatus.Refunded)));
    }

    [Fact]
    public void Refunded_order_with_an_approved_dispute_gives_back_the_dispute_refund()
    {
        Assert.Equal(
            new OrderMoneySplit(262_500m, 90_000m, 157_500m, Held: 0m, Revenue: 15_000m),
            OrderMoney.Split(Row(EscrowStatus.Refunded, paidOut: 90_000m, approvedRefund: 157_500m)));
    }

    [Fact]
    public void Loaded_order_is_split_like_its_projected_columns()
    {
        var escrow = new EscrowTransaction
        {
            Status = EscrowStatus.Refunded,
            TotalBuyerPaid = 262_500m,
            PayoutTransaction = new PayoutTransaction { Amount = 90_000m, Status = PayoutStatus.Success },
            Dispute = new Dispute { Resolution = DisputeResolution.RefundBuyer, RefundAmount = 157_500m }
        };

        Assert.Equal(
            OrderMoney.Split(Row(EscrowStatus.Refunded, paidOut: 90_000m, approvedRefund: 157_500m)),
            OrderMoney.Split(escrow));
        Assert.Equal(
            new OrderMoneySplit(262_500m, 0m, 0m, Held: 262_500m, Revenue: 0m),
            OrderMoney.Split(new EscrowTransaction { Status = EscrowStatus.Locked, TotalBuyerPaid = 262_500m }));
    }

    [Fact]
    public void Totals_add_up_to_the_inflow()
    {
        var totals = OrderMoney.Sum(
        [
            Row(EscrowStatus.Released, paidOut: 225_000m),
            Row(EscrowStatus.Refunded, paidOut: 90_000m, approvedRefund: 157_500m),
            Row(EscrowStatus.Locked),
            Row(EscrowStatus.Pending)
        ]);

        Assert.Equal(3 * 262_500m, totals.Inflow);
        Assert.Equal(315_000m, totals.PaidOut);
        Assert.Equal(157_500m, totals.Refunded);
        Assert.Equal(262_500m, totals.Held);
        Assert.Equal(52_500m, totals.NetRevenue);
        Assert.Equal(262_500m, totals.Gmv);
        Assert.Equal(1, totals.OpenCount);
        Assert.Equal(totals.Inflow, totals.Held + totals.PaidOut + totals.Refunded + totals.NetRevenue);
    }

    private static OrderMoneyRow Row(
        EscrowStatus status,
        decimal? paidOut = null,
        PayoutStatus payoutStatus = PayoutStatus.Success,
        decimal? approvedRefund = null) => new()
    {
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        TotalBuyerPaid = 262_500m,
        PayoutStatus = paidOut.HasValue ? payoutStatus : null,
        PayoutAmount = paidOut,
        DisputeResolution = approvedRefund.HasValue ? DisputeResolution.RefundBuyer : null,
        DisputeRefundAmount = approvedRefund
    };
}
