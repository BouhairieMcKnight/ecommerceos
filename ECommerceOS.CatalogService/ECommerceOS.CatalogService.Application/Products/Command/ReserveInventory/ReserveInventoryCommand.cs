namespace ECommerceOS.CatalogService.Application.Products.Command.ReserveInventory;

/// <summary>Holds stock for an order. Repeating it for the same order does not take the stock twice.</summary>
public record ReserveInventoryCommand : ICommand
{
    public required OrderId OrderId { get; init; }
    public required Dictionary<ProductId, int> ReserveProducts { get; init; }
}
