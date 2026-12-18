namespace ECommerceOS.CatalogService.Application.Common.Interfaces;

/// <summary>Stock held for orders. Every operation is atomic and safe to repeat for the same order.</summary>
public interface IInventoryReservations
{
    /// <summary>Takes the stock for all products, or for none when any of them is short.</summary>
    Task<Result> ReserveAsync(
        OrderId orderId, IReadOnlyDictionary<ProductId, int> products, CancellationToken cancellationToken = default);

    /// <summary>Puts the order's stock back. Does nothing when there is none or it was already released.</summary>
    Task ReleaseAsync(OrderId orderId, CancellationToken cancellationToken = default);

    /// <summary>The order is paid: removes its products from the buyer's cart.</summary>
    Task CompleteAsync(OrderId orderId, UserId customerId, CancellationToken cancellationToken = default);
}
