using ECommerceOS.OrderService.Application.Orders.Command.CancelOrder;
using ECommerceOS.OrderService.Domain.Orders;
using ECommerceOS.OrderService.Infrastructure.Persistence;
using ECommerceOS.OrderService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using ECommerceOS.Shared.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ECommerceOS.Checkout.Tests;

/// <summary>Every step of a checkout survives a restart that loses the message it was waiting for.</summary>
public sealed class RestartTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private readonly UserId _buyer = new(Guid.NewGuid());

    private async Task<(CheckoutWorld World, ProductId Lamp)> StartAsync()
    {
        var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);
        await world.AddToCartAsync(_buyer, lamp.Id, 2);
        return (world, lamp.Id);
    }

    private static Task WaitUntilLost(CheckoutWorld world, string message) =>
        world.Eventually(() => Task.FromResult(world.Lost.Count(message) > 0), $"{message} to be lost");

    // The command is lost, or its answer is lost after the work was done.
    [Theory]
    [InlineData("ReserveInventory")]
    [InlineData("ReserveSucceeded")]
    [InlineData("SubmitOrder")]
    [InlineData("SubmitOrderSucceeded")]
    [InlineData("CapturePayment")]
    [InlineData("PaymentIntentCompleted")]
    [InlineData("ConfirmOrder")]
    [InlineData("ConfirmOrderSucceeded")]
    public async Task PaidCheckout_CompletesOnceAfterRestart(string lostMessage)
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        world.Lost.Lose(lostMessage);
        var (transaction, total) = await world.PayAsync(_buyer, authorizedFirst: true);
        await WaitUntilLost(world, lostMessage);

        await world.RestartAsync();
        Assert.True(await world.IsWaitingAsync(transaction), "The checkout should be stuck until it is resumed");
        await world.RecoverAsync();

        await world.Eventually(async () => await world.SagasAsync(transaction) == ("Completed", "Captured"), "both sagas to finish");
        Assert.Equal(OrderStatus.Delivering, (await world.OrderAsync(transaction))!.Status);
        Assert.Equal(total, world.Stripe.Captured[transaction]);
        Assert.Empty(world.Stripe.Voided);
        Assert.Empty(world.Stripe.Refunded);
        Assert.Equal(8, await world.StockAsync(lamp));
    }

    [Theory]
    [InlineData("CancelTransaction")]
    [InlineData("TransactionSuccessfullyCancelled")]
    public async Task CancelledOrder_IsRefundedOnceAfterRestart(string lostMessage)
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        var (transaction, total) = await world.PayAsync(_buyer);
        await world.Eventually(async () => await world.SagasAsync(transaction) == ("Completed", "Captured"), "payment");
        await world.RestartAsync(); // The finished checkout is remembered too.
        world.Lost.Lose(lostMessage);

        var order = (await world.OrderAsync(transaction))!;
        await CheckoutWorld.SendAsync(world.Orders, new CancelOrderCommand(order.Id, _buyer));
        await WaitUntilLost(world, lostMessage);
        await world.RestartAsync();
        Assert.True(await world.IsWaitingAsync(transaction), "The checkout should be stuck until it is resumed");
        await world.RecoverAsync();

        await world.Eventually(async () => (await world.SagasAsync(transaction)).Payment == "Closed", "the refund");
        await world.Eventually(async () => await world.StockAsync(lamp) == 10, "the stock to return");
        Assert.Equal(total, world.Stripe.Refunded[transaction]);
        Assert.Equal(total, await world.RecordedRefundAsync(transaction));
    }

    [Theory]
    [InlineData("RejectCheckout")]
    [InlineData("CheckoutRejected")]
    public async Task OutOfStock_ReleasesPaymentAfterRestart(string lostMessage)
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        await CheckoutTests.ReserveAsync(world, new OrderId(Guid.NewGuid()), (lamp, 9));
        world.Lost.Lose(lostMessage);
        var (transaction, _) = await world.PayAsync(_buyer, authorizedFirst: true);
        await WaitUntilLost(world, lostMessage);

        await world.RestartAsync();
        Assert.True(await world.IsWaitingAsync(transaction), "The checkout should be stuck until it is resumed");
        await world.RecoverAsync();

        await world.Eventually(async () => await world.SagasAsync(transaction) == ("Closed", "Closed"), "both sagas to finish");
        Assert.True(world.Stripe.Voided.ContainsKey(transaction));
        Assert.Single(world.Events.OfType<OrderFailed>());
        Assert.Equal(1, await world.StockAsync(lamp));
    }

    [Theory]
    [InlineData("CancelOrder")]
    [InlineData("OrderCancellationCompleted")]
    public async Task DeclinedPayment_CancelsOrderAfterRestart(string lostMessage)
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        world.Stripe.DeclineCapture = true;
        world.Lost.Lose(lostMessage);
        var (transaction, _) = await world.PayAsync(_buyer);
        await WaitUntilLost(world, lostMessage);

        await world.RestartAsync();
        Assert.True(await world.IsWaitingAsync(transaction), "The checkout should be stuck until it is resumed");
        await world.RecoverAsync();

        await world.Eventually(async () => await world.SagasAsync(transaction) == ("Closed", "Closed"), "both sagas to finish");
        await world.Eventually(async () => await world.StockAsync(lamp) == 10, "the stock to return");
        Assert.Equal(OrderStatus.Cancelled, (await world.OrderAsync(transaction))!.Status);
    }

    [Fact]
    public async Task RejectedRefund_IsTriedAgain()
    {
        var (world, _) = await StartAsync();
        await using var __ = world;
        var (transaction, total) = await world.PayAsync(_buyer);
        await world.Eventually(async () => await world.SagasAsync(transaction) == ("Completed", "Captured"), "payment");
        world.Stripe.RejectRefunds = true;

        await CheckoutWorld.SendAsync(world.Orders, new CancelOrderCommand((await world.OrderAsync(transaction))!.Id, _buyer));
        await world.Eventually(() => Task.FromResult(world.Problems.Any(p => p.Contains("Stripe is down"))), "the failure to be logged");
        Assert.Empty(world.Stripe.Refunded);

        world.Stripe.RejectRefunds = false;
        await world.RecoverAsync();

        await world.Eventually(async () => (await world.SagasAsync(transaction)).Payment == "Closed", "the refund");
        Assert.Equal(total, world.Stripe.Refunded[transaction]);
        Assert.Equal(total, await world.RecordedRefundAsync(transaction));
    }

    /// <summary>The SQL that upgrades an existing database must build the same table as EF does for a new one.</summary>
    [Fact]
    public async Task UpgradeSql_MatchesTheModel()
    {
        var (world, _) = await StartAsync();
        await using var __ = world;
        await CheckoutWorld.InScope<OrderDbContext>(world.Orders, db =>
            AssertSameTable(db, "order_sagas", OrderStateConfiguration.EnsureTableSql));
        await CheckoutWorld.InScope<PaymentDbContext>(world.Payments, db =>
            AssertSameTable(db, "checkout_sagas", CheckoutStateConfiguration.EnsureTableSql));
    }

    private static async Task AssertSameTable(DbContext db, string table, string ensureSql)
    {
        var fromModel = await DescribeAsync(db, table);
        Assert.Contains("correlation_id", fromModel);
        Assert.Contains("CREATE INDEX", fromModel);

        await db.Database.ExecuteSqlRawAsync(ensureSql); // Leaves an existing table alone.
        Assert.Equal(fromModel, await DescribeAsync(db, table));

        await db.Database.ExecuteSqlRawAsync("DROP TABLE " + table);
        await db.Database.ExecuteSqlRawAsync(ensureSql);
        Assert.Equal(fromModel, await DescribeAsync(db, table));
    }

    private static async Task<string> DescribeAsync(DbContext db, string table)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
                SELECT concat_ws(' ', column_name, data_type, character_maximum_length, is_nullable) AS line
                FROM information_schema.columns WHERE table_name = @table
                UNION ALL SELECT indexdef FROM pg_indexes WHERE tablename = @table) lines
            """, connection);
        command.Parameters.AddWithValue("table", table);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
