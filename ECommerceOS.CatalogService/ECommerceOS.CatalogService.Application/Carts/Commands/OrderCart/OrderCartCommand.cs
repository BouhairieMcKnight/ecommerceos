namespace ECommerceOS.CatalogService.Application.Carts.Commands.OrderCart;

/// <summary>
/// Turns a cart into a placed order: announces its items as reserved for the order and empties the cart.
/// Send it only after <see cref="Products.Command.ReserveInventory.ReserveInventoryCommand"/> succeeded for the order;
/// it does not change stock itself.
/// </summary>
public record OrderCartCommand(
    OrderId OrderId,
    CartId CartId) : ICommand;
