using System.Text.Json;
using ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;
using ECommerceOS.CatalogService.Domain.Products;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.OrderService.Domain.Orders;
using ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.Shared.Result;
using ECommerceOS.Shared.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using CatalogCleanup = ECommerceOS.CatalogService.Infrastructure.Background.IdempotencyCleanupJob;
using PaymentCleanup = ECommerceOS.PaymentService.Infrastructure.Background.IdempotencyCleanupJob;
using IIdempotencyService = ECommerceOS.Shared.Idempotency.IIdempotencyService;
using CatalogIdempotency = ECommerceOS.CatalogService.Infrastructure.Idempotency.IdempotencyService;
using PaymentIdempotency = ECommerceOS.PaymentService.Infrastructure.Idempotency.IdempotencyService;

namespace ECommerceOS.Checkout.Tests;

/// <summary>The same X-Idempotency-Key does the work once and gets the same answer; a failure can be retried.</summary>
public sealed class RepeatedRequestTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private readonly UserId _buyer = new(Guid.NewGuid());
    private readonly Guid _key = Guid.NewGuid();

    private async Task<(CheckoutWorld World, Product Lamp)> StartAsync()
    {
        var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        return (world, await world.AddProductAsync(cents: 1500, stock: 10));
    }

    [Fact]
    public async Task AddToCart_RepeatedGivesTheSameAnswerOnce()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;

        var first = await world.AddToCartAsync(_buyer, lamp.Id, 2, _key);
        // The stock is gone by the time of the repeat; that must not change the answer.
        Assert.True((await CheckoutTests.ReserveAsync(world, new OrderId(Guid.NewGuid()), (lamp.Id, 10))).IsSuccess);
        var repeat = await world.AddToCartAsync(_buyer, lamp.Id, 2, _key);

        Assert.True(first.IsSuccess, first.Error?.Description);
        Assert.True(repeat.IsSuccess, repeat.Error?.Description);
        Assert.Equal(JsonSerializer.Serialize(first.Value), JsonSerializer.Serialize(repeat.Value));
        Assert.Equal(1500m, Assert.Single(repeat.Value!.CartItems).Price.Amount);
        Assert.Equal(1, (await world.CartAsync(_buyer))!.Count);
    }

    [Fact]
    public async Task SameKeyFromAnotherBuyer_IsAnotherRequest()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        var other = new UserId(Guid.NewGuid());

        await world.AddToCartAsync(_buyer, lamp.Id, 2, _key);
        var theirs = await world.AddToCartAsync(other, lamp.Id, 1, _key);

        Assert.Equal(other, theirs.Value!.CustomerId);
        Assert.Equal(1, Assert.Single(theirs.Value.CartItems).Quantity);
    }

    [Fact]
    public async Task FailedRequests_CanBeRetriedWithTheSameKey()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;

        Assert.False((await world.AddToCartAsync(_buyer, lamp.Id, 99, _key)).IsSuccess);
        Assert.True((await world.AddToCartAsync(_buyer, lamp.Id, 1, _key)).IsSuccess);

        world.Images.IsDown = true;
        await Assert.ThrowsAsync<IOException>(() => UploadAsync(world, lamp));
        world.Images.IsDown = false;
        Assert.True((await UploadAsync(world, lamp)).IsSuccess);
        Assert.True((await UploadAsync(world, lamp)).IsSuccess);
        Assert.Equal(1, world.Images.Uploads);
    }

    [Fact]
    public async Task SimultaneousRepeats_DoTheWorkOnce()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => UploadAsync(world, lamp)));

        Assert.Equal(1, world.Images.Uploads);
        Assert.Contains(results, r => r.IsSuccess);
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal(ErrorType.Conflict, r.Error!.Type));
        Assert.True((await UploadAsync(world, lamp)).IsSuccess);
    }

    [Fact]
    public async Task Refund_RepeatedReturnsTheFirstRefund()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        await world.AddToCartAsync(_buyer, lamp.Id, 2);
        var (transaction, total) = await world.PayAsync(_buyer);
        await world.Eventually(async () => (await world.OrderAsync(transaction))?.Status == OrderStatus.Delivering, "confirmation");

        world.Stripe.RejectRefunds = true;
        Assert.False((await RefundAsync(world, transaction)).IsSuccess);
        world.Stripe.RejectRefunds = false;
        var first = await RefundAsync(world, transaction);
        var repeat = await RefundAsync(world, transaction);

        Assert.True(first.IsSuccess, first.Error?.Description);
        Assert.Equal(first.Value, repeat.Value);
        Assert.Equal(500, world.Stripe.Refunded[transaction]);
        Assert.Equal(500, await world.RecordedRefundAsync(transaction));
        Assert.True(total > 500);
    }

    [Fact]
    public async Task Cleanup_DeletesOnlyOldAnswers()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        var (old, recent) = (Guid.NewGuid(), Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;

        await CheckoutWorld.InScope<CatalogDbContext>(world.Catalog, async db =>
        {
            await AddAsync(new CatalogIdempotency(db));
            await db.Database.ExecuteSqlAsync($"UPDATE idempotency_requests SET \"CreatedOnUtc\" = {now.AddDays(-8)} WHERE \"Id\" = {old}");
            await db.Database.ExecuteSqlAsync($"UPDATE idempotency_requests SET \"CreatedOnUtc\" = {now.AddDays(-6)} WHERE \"Id\" = {recent}");
            await new CatalogCleanup(new CatalogIdempotency(db), NullLogger<CatalogCleanup>.Instance).DeleteOldAsync(now, default);
            await AssertOnlyRecentAsync(new CatalogIdempotency(db));
        });
        await CheckoutWorld.InScope<PaymentDbContext>(world.Payments, async db =>
        {
            await AddAsync(new PaymentIdempotency(db));
            await db.Database.ExecuteSqlAsync($"UPDATE idempotent_requests SET created_on_utc = {now.AddDays(-8)} WHERE id = {old}");
            await db.Database.ExecuteSqlAsync($"UPDATE idempotent_requests SET created_on_utc = {now.AddDays(-6)} WHERE id = {recent}");
            await new PaymentCleanup(new PaymentIdempotency(db), NullLogger<PaymentCleanup>.Instance).DeleteOldAsync(now, default);
            await AssertOnlyRecentAsync(new PaymentIdempotency(db));
        });

        async Task AddAsync(IIdempotencyService requests)
        {
            foreach (var id in new[] { old, recent })
            {
                Assert.True(await requests.TryBeginAsync(id, "Test"));
                await requests.CompleteAsync(id, "answer");
            }
        }

        async Task AssertOnlyRecentAsync(IIdempotencyService requests)
        {
            Assert.Null(await requests.GetResponseAsync(old));
            Assert.Equal("answer", await requests.GetResponseAsync(recent));
            Assert.True(await requests.TryBeginAsync(old, "Test"), "A deleted key can be used again");
        }
    }

    [Fact]
    public async Task ExistingDatabases_GetTheAnswerColumn()
    {
        var (world, lamp) = await StartAsync();
        await using var _ = world;
        await CheckoutWorld.InScope<CatalogDbContext>(world.Catalog, db =>
            RecreateColumnAsync(db, "ALTER TABLE idempotency_requests DROP COLUMN \"Response\"", CatalogIdempotency.EnsureResponseColumnSql));
        await CheckoutWorld.InScope<PaymentDbContext>(world.Payments, db =>
            RecreateColumnAsync(db, "ALTER TABLE idempotent_requests DROP COLUMN response", PaymentIdempotency.EnsureResponseColumnSql));

        await world.AddToCartAsync(_buyer, lamp.Id, 2, _key);
        Assert.True((await world.AddToCartAsync(_buyer, lamp.Id, 2, _key)).IsSuccess);
        await CheckoutWorld.InScope<PaymentDbContext>(world.Payments, async db =>
            Assert.Empty(await db.IdempotentRequests.ToListAsync()));
    }

    private static async Task RecreateColumnAsync(DbContext db, string drop, string ensure)
    {
        await db.Database.ExecuteSqlRawAsync(ensure); // Leaves an existing column alone.
        await db.Database.ExecuteSqlRawAsync(drop);
        await db.Database.ExecuteSqlRawAsync(ensure);
    }

    private async Task<Result> UploadAsync(CheckoutWorld world, Product product)
    {
        await using var scope = world.Catalog.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(new UploadProductImagesCommand(
            _key, [new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "files", "front.jpg")],
            product.Id, ["front.jpg"], product.SellerId, IsAdmin: false));
    }

    private async Task<Result<RefundTransactionResponse>> RefundAsync(CheckoutWorld world, TransactionId transaction)
    {
        await using var scope = world.Payments.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RefundTransactionCommand
        {
            IdempotentCommandId = _key,
            TransactionId = transaction,
            RequestedBy = new UserId(Guid.Empty),
            RequesterRole = RefundRequesterRole.Admin,
            Amount = 500
        });
    }
}
