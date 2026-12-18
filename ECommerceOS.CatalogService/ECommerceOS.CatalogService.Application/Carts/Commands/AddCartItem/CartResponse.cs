using ECommerceOS.CatalogService.Domain.Carts;

namespace ECommerceOS.CatalogService.Application.Carts.Commands.AddCartItem;

/// <summary>The cart as returned to the buyer. Unlike <see cref="Cart"/> it can be saved as JSON and read back.</summary>
public sealed record CartResponse(CartId Id, UserId CustomerId, int Count, IReadOnlyList<CartItemResponse> CartItems)
{
    public static CartResponse From(Cart cart) => new(cart.Id, cart.CustomerId, cart.Count,
        cart.CartItems.Select(item => new CartItemResponse(item.Id, item.CartId, item.ProductId, item.SellerId,
            item.Name, item.Description, item.ImageUrl, item.Price, item.Quantity)).ToList());
}

public sealed record CartItemResponse(
    CartItemId Id,
    CartId CartId,
    ProductId ProductId,
    UserId SellerId,
    string Name,
    string Description,
    string ImageUrl,
    Money Price,
    int Quantity);
