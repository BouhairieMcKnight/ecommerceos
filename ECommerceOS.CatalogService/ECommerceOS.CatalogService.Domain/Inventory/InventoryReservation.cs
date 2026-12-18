namespace ECommerceOS.CatalogService.Domain.Inventory;

/// <summary>
/// Stock held for one product of an order. The row makes reserving, releasing and completing idempotent,
/// because the messages that trigger them can be delivered more than once.
/// </summary>
public class InventoryReservation
{
    public OrderId OrderId { get; private set; } = null!;
    public ProductId ProductId { get; private set; } = null!;
    public int Quantity { get; private set; }
    public DateTimeOffset ReservedOn { get; private set; }

    /// <summary>Set once the order is paid and its items have left the buyer's cart.</summary>
    public DateTimeOffset? CompletedOn { get; private set; }

    /// <summary>Set once the stock has been put back.</summary>
    public DateTimeOffset? ReleasedOn { get; private set; }

    private InventoryReservation()
    {
    }

    public static InventoryReservation Create(OrderId orderId, ProductId productId, int quantity, DateTimeOffset now) =>
        new() { OrderId = orderId, ProductId = productId, Quantity = quantity, ReservedOn = now };
}
