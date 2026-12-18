using ECommerceOS.CatalogService.Application.Common.Interfaces;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.OrderService.Application.Orders.Command.CancelOrder;
using ECommerceOS.OrderService.Domain.Orders;
using ECommerceOS.PaymentService.Application.Transactions.Command.FailTransaction;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using ECommerceOS.Shared.Result;
using ECommerceOS.Shared.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerceOS.Checkout.Tests;

public sealed class CheckoutTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private readonly UserId _buyer = new(Guid.NewGuid());

    private async Task<CheckoutWorld> StartAsync(bool duplicates = false)
    {
        var world = new CheckoutWorld { DuplicateDelivery = duplicates };
        await world.StartAsync(postgres.ConnectionString);
        return world;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PaidCheckout_ConfirmsOrderTakesStockAndEmptiesCart(bool authorizedFirst, bool duplicates)
    {
        await using var world = await StartAsync(duplicates);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);
        var chair = await world.AddProductAsync(cents: 9900, stock: 10);
        await world.AddToCartAsync(_buyer, lamp.Id, 2);

        var (transaction, total) = await world.PayAsync(_buyer, authorizedFirst);

        await world.Eventually(async () => (await world.OrderAsync(transaction))?.Status == OrderStatus.Delivering, "confirmation");
        await world.Eventually(async () => (await world.CartAsync(_buyer))!.Count == 0, "an empty cart");
        Assert.Equal(3000, total);
        Assert.Equal(3000, world.Stripe.Captured[transaction]);
        Assert.Equal(8, await world.StockAsync(lamp.Id));
        Assert.Equal(10, await world.StockAsync(chair.Id));
        var item = Assert.Single((await world.OrderAsync(transaction))!.OrderItems);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(3000m, item.Price.Amount);
        Assert.Empty(world.Stripe.Voided);
        Assert.Empty(world.Stripe.Refunded);
    }

    [Fact]
    public async Task OutOfStock_CreatesNoOrderAndReleasesPayment()
    {
        await using var world = await StartAsync();
        var plenty = await world.AddProductAsync(cents: 500, stock: 10);
        var scarce = await world.AddProductAsync(cents: 1500, stock: 2);
        await world.AddToCartAsync(_buyer, plenty.Id, 1);
        await world.AddToCartAsync(_buyer, scarce.Id, 2);
        // Someone else buys one between the cart and the payment.
        await ReserveAsync(world, new OrderId(Guid.NewGuid()), (scarce.Id, 1));

        var (transaction, _) = await world.PayAsync(_buyer, authorizedFirst: true);

        await world.Eventually(() => Task.FromResult(world.Stripe.Voided.ContainsKey(transaction)), "the payment to be voided");
        Assert.Null(await world.OrderAsync(transaction));
        Assert.Empty(world.Stripe.Captured);
        Assert.Equal(10, await world.StockAsync(plenty.Id));
        Assert.Equal(1, await world.StockAsync(scarce.Id));
        Assert.Equal(2, (await world.CartAsync(_buyer))!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingAPaidOrder_RefundsOnceAndRestocksOnce(bool duplicates)
    {
        await using var world = await StartAsync(duplicates);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);
        await world.AddToCartAsync(_buyer, lamp.Id, 2);
        var (transaction, total) = await world.PayAsync(_buyer);
        await world.Eventually(async () => (await world.OrderAsync(transaction))?.Status == OrderStatus.Delivering, "confirmation");
        var order = (await world.OrderAsync(transaction))!;

        await CheckoutWorld.SendAsync(world.Orders, new CancelOrderCommand(order.Id, _buyer));

        await world.Eventually(() => Task.FromResult(world.Stripe.Refunded.ContainsKey(transaction)), "the refund");
        await world.Eventually(async () => await world.StockAsync(lamp.Id) == 10, "the stock to return");
        Assert.Equal(OrderStatus.Cancelled, (await world.OrderAsync(transaction))!.Status);

        await CheckoutWorld.SendAsync(world.Orders, new CancelOrderCommand(order.Id, _buyer));
        Assert.Single(world.Events.OfType<OrderCancelled>());
        Assert.Equal(total, world.Stripe.Refunded[transaction]);
        Assert.Equal(10, await world.StockAsync(lamp.Id));
    }

    [Fact]
    public async Task DeclinedPayment_CancelsOrderAndRestocks()
    {
        await using var world = await StartAsync();
        world.Stripe.DeclineCapture = true;
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);
        await world.AddToCartAsync(_buyer, lamp.Id, 2);

        var (transaction, _) = await world.PayAsync(_buyer);

        await world.Eventually(async () => (await world.OrderAsync(transaction))?.Status == OrderStatus.Cancelled, "cancellation");
        await world.Eventually(async () => await world.StockAsync(lamp.Id) == 10, "the stock to return");
        Assert.True(world.Stripe.Voided.ContainsKey(transaction));
        Assert.Empty(world.Stripe.Captured);
    }

    [Fact]
    public async Task Cart_UsesCatalogPriceAndRejectsNonPositiveQuantities()
    {
        await using var world = await StartAsync();
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);

        Assert.False((await world.AddToCartAsync(_buyer, lamp.Id, -1)).IsSuccess);
        Assert.False((await world.AddToCartAsync(_buyer, lamp.Id, 0)).IsSuccess);
        var cart = (await world.AddToCartAsync(_buyer, lamp.Id, 1)).Value!;

        var item = Assert.Single(cart.CartItems);
        Assert.Equal(1500m, item.Price.Amount);
        Assert.Equal(lamp.SellerId, item.SellerId);

        // A price change after the item was added is what the buyer is charged.
        await CheckoutWorld.InScope<CatalogDbContext>(world.Catalog, async db =>
        {
            var product = await db.Products.SingleAsync(p => p.Id == lamp.Id);
            product.UpdatePrice(Money.Create("usd", 2000m)!);
            await db.SaveChangesAsync();
        });
        await CheckoutWorld.InScope<ICartRepository>(world.Catalog, async carts =>
        {
            var line = Assert.Single((await carts.GetCheckoutRequestAsync(_buyer)).Value!);
            Assert.Equal(2000f, line.Price.Amount);
        });
    }

    [Fact]
    public async Task ConcurrentOrders_NeverOversell()
    {
        await using var world = await StartAsync();
        var first = await world.AddProductAsync(cents: 100, stock: 3);
        var second = await world.AddProductAsync(cents: 100, stock: 3);

        // Opposite line order, to provoke deadlocks.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0
            ? ReserveAsync(world, new OrderId(Guid.NewGuid()), (first.Id, 1), (second.Id, 1))
            : ReserveAsync(world, new OrderId(Guid.NewGuid()), (second.Id, 1), (first.Id, 1))));

        Assert.Equal(3, results.Count(r => r.IsSuccess));
        Assert.Equal(0, await world.StockAsync(first.Id));
        Assert.Equal(0, await world.StockAsync(second.Id));
    }

    internal static async Task<Result> ReserveAsync(
        CheckoutWorld world, OrderId order, params (ProductId Product, int Quantity)[] lines)
    {
        await using var scope = world.Catalog.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IInventoryReservations>()
            .ReserveAsync(order, lines.ToDictionary(l => l.Product, l => l.Quantity));
    }
}
