using Microsoft.Extensions.DependencyInjection;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// The three seed orders (BTC-SEED-TX-888/887/886) are Released, so their seller was paid. Each one
/// gets a Success payout row from the seeder, otherwise the admin money cards count the 333,000 that
/// went to the seller as platform revenue. On a database seeded before this change, a Keep startup
/// adds the missing rows once and changes nothing else.
/// </summary>
public sealed class SeedOrderPayoutTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private static readonly Guid SeedOrder888 = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee01");
    private static readonly Guid SeedOrder887 = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee02");
    private static readonly Guid SeedOrder886 = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeee03");
    private static readonly Guid[] SeedOrders = [SeedOrder888, SeedOrder887, SeedOrder886];

    [Fact]
    public async Task Each_released_seed_order_has_one_success_payout_of_the_seller_net()
    {
        await Seed(keepExistingData: false);

        Assert.Equal("PO-SEED-888|Success|108000.00|0071009876543", await PayoutOf(SeedOrder888));
        Assert.Equal("PO-SEED-887|Success|90000.00|0071009876543", await PayoutOf(SeedOrder887));
        Assert.Equal("PO-SEED-886|Success|135000.00|0071009876543", await PayoutOf(SeedOrder886));
        // Paid to the seller of the seed order, at the seller's net, with a processed time.
        Assert.Equal(3L, await f.Sql(f.Database.CoreConnection,
            """
            SELECT count(*) FROM payout_transactions p JOIN escrow_transactions e ON e.id = p.escrow_id
            WHERE e.id = ANY(@ids) AND e.status = 'Released' AND p.seller_id = e.seller_id
              AND p.amount = e.net_seller_payout AND p.processed_at IS NOT NULL
            """, ("ids", SeedOrders)));
    }

    [Fact]
    public async Task Keep_startup_adds_missing_seed_payouts_once_and_changes_no_other_payout()
    {
        await Seed(keepExistingData: false);
        // A database seeded before this change: two seed orders without a payout row, and one seed
        // order whose payout row already exists with other values (it must stay as it is).
        await f.Sql(f.Database.CoreConnection,
            "DELETE FROM payout_transactions WHERE escrow_id = ANY(@ids)", ("ids", new[] { SeedOrder888, SeedOrder886 }));
        await f.Sql(f.Database.CoreConnection,
            "UPDATE payout_transactions SET status = 'Failed', amount = 1 WHERE escrow_id = @id", ("id", SeedOrder887));
        // A Released order that is not a seed order and has no payout: the seeder must not pay it.
        var otherOrder = Guid.NewGuid();
        await f.Sql(f.Database.CoreConnection,
            """
            INSERT INTO escrow_transactions
            SELECT (jsonb_populate_record(NULL::escrow_transactions, to_jsonb(e) ||
                jsonb_build_object('id', @order, 'payment_reference', 'TSNOTSEED1',
                                   'bank_transaction_reference', 'FT_NOT_SEED_1'))).*
            FROM escrow_transactions e WHERE e.id = @template
            """, ("order", otherOrder), ("template", SeedOrder888));
        var otherPayouts = await OtherPayoutsSnapshot();

        try
        {
            await Seed(keepExistingData: true);
            await Seed(keepExistingData: true);

            Assert.Equal("PO-SEED-888|Success|108000.00|0071009876543", await PayoutOf(SeedOrder888));
            Assert.Equal("PO-SEED-886|Success|135000.00|0071009876543", await PayoutOf(SeedOrder886));
            Assert.Equal("PO-SEED-887|Failed|1.00|0071009876543", await PayoutOf(SeedOrder887));
            Assert.Equal(1L, await f.Sql(f.Database.CoreConnection,
                "SELECT count(*) FROM payout_transactions WHERE escrow_id = @id", ("id", SeedOrder888)));
            Assert.Equal(0L, await f.Sql(f.Database.CoreConnection,
                "SELECT count(*) FROM payout_transactions WHERE escrow_id = @id", ("id", otherOrder)));
            Assert.Equal(otherPayouts, await OtherPayoutsSnapshot());
        }
        finally
        {
            await f.Sql(f.Database.CoreConnection,
                "UPDATE payout_transactions p SET status = 'Success', amount = e.net_seller_payout FROM escrow_transactions e WHERE e.id = p.escrow_id AND e.id = @id",
                ("id", SeedOrder887));
            await f.Sql(f.Database.CoreConnection, "DELETE FROM escrow_transactions WHERE id = @id", ("id", otherOrder));
        }
    }

    private async Task Seed(bool keepExistingData)
    {
        using var scope = f.Core.Services.CreateScope();
        await DatabaseSeeder.SeedTicketShieldAsync(
            scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>(), keepExistingData: keepExistingData);
    }

    private async Task<object?> PayoutOf(Guid order) => await f.Sql(f.Database.CoreConnection,
        "SELECT payout_code || '|' || status || '|' || amount || '|' || recipient_account_number FROM payout_transactions WHERE escrow_id = @id",
        ("id", order));

    private async Task<object?> OtherPayoutsSnapshot() => await f.Sql(f.Database.CoreConnection,
        """
        SELECT coalesce(string_agg(id || '|' || status || '|' || amount || '|' || updated_at, ',' ORDER BY id), '')
        FROM payout_transactions WHERE NOT (escrow_id = ANY(@ids))
        """, ("ids", SeedOrders));
}
