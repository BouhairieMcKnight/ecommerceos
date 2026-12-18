using ECommerceOS.CatalogService.Domain.Carts;
using ECommerceOS.CatalogService.Domain.Inventory;

namespace ECommerceOS.CatalogService.Infrastructure.Inventory;

public class InventoryReservations(CatalogDbContext dbContext) : IInventoryReservations
{
    public Task<Result> ReserveAsync(
        OrderId orderId, IReadOnlyDictionary<ProductId, int> products, CancellationToken cancellationToken = default)
    {
        if (products.Count == 0 || products.Values.Any(quantity => quantity <= 0))
        {
            return Task.FromResult(Result.Failure(ProductErrors.NotValidProduct));
        }

        return InTransactionAsync(async ct =>
        {
            var existing = await dbContext.InventoryReservations.AsNoTracking()
                .Where(r => r.OrderId == orderId)
                .ToListAsync(ct);

            if (existing.Count > 0)
            {
                return existing.Any(r => r.ReleasedOn != null)
                    ? Result.Failure(ProductErrors.OperationConflict(
                        "Inventory.Released", "The stock for this order was already released"))
                    : Result.Success();
            }

            // A fixed order keeps two orders for the same products from deadlocking.
            foreach (var (productId, quantity) in products.OrderBy(p => p.Key.Value))
            {
                var updated = await dbContext.Products
                    .Where(p => p.Id == productId && p.Quantity >= quantity)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Quantity, p => p.Quantity - quantity), ct);

                if (updated == 0)
                {
                    return Result.Failure(ProductErrors.OutOfStock(productId));
                }

                dbContext.InventoryReservations.Add(
                    InventoryReservation.Create(orderId, productId, quantity, DateTimeOffset.UtcNow));
            }

            await dbContext.SaveChangesAsync(ct);
            return Result.Success();
        }, cancellationToken);
    }

    public Task ReleaseAsync(OrderId orderId, CancellationToken cancellationToken = default) =>
        InTransactionAsync(async ct =>
        {
            DateTimeOffset? now = DateTimeOffset.UtcNow;
            var claimed = await dbContext.InventoryReservations
                .Where(r => r.OrderId == orderId && r.ReleasedOn == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReleasedOn, now), ct);

            if (claimed == 0)
            {
                return Result.Success();
            }

            var lines = await dbContext.InventoryReservations.AsNoTracking()
                .Where(r => r.OrderId == orderId)
                .ToListAsync(ct);

            foreach (var line in lines.OrderBy(l => l.ProductId.Value))
            {
                await dbContext.Products
                    .Where(p => p.Id == line.ProductId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Quantity, p => p.Quantity + line.Quantity), ct);
            }

            return Result.Success();
        }, cancellationToken);

    public Task CompleteAsync(OrderId orderId, UserId customerId, CancellationToken cancellationToken = default) =>
        InTransactionAsync(async ct =>
        {
            DateTimeOffset? now = DateTimeOffset.UtcNow;
            var claimed = await dbContext.InventoryReservations
                .Where(r => r.OrderId == orderId && r.CompletedOn == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedOn, now), ct);

            if (claimed == 0)
            {
                return Result.Success();
            }

            var productIds = await dbContext.InventoryReservations.AsNoTracking()
                .Where(r => r.OrderId == orderId)
                .Select(r => r.ProductId)
                .ToListAsync(ct);

            var cart = await dbContext.Set<Cart>().FirstOrDefaultAsync(c => c.CustomerId == customerId, ct);
            cart?.RemoveProducts(productIds);
            await dbContext.SaveChangesAsync(ct);
            return Result.Success();
        }, cancellationToken);

    /// <summary>Commits on success, rolls back on failure, and repeats the whole unit on a transient database error.</summary>
    private Task<Result> InTransactionAsync(
        Func<CancellationToken, Task<Result>> work, CancellationToken cancellationToken) =>
        dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            dbContext.ChangeTracker.Clear();
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

            var result = await work(ct);
            if (result.IsSuccess)
            {
                await transaction.CommitAsync(ct);
            }
            else
            {
                await transaction.RollbackAsync(ct);
                dbContext.ChangeTracker.Clear();
            }

            return result;
        }, cancellationToken);
}
