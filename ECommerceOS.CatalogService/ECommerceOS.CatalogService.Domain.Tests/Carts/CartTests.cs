using ECommerceOS.CatalogService.Domain.Carts;

namespace ECommerceOS.CatalogService.Domain.Tests.Carts;

public sealed class CartTests
{
    [Fact]
    public void AddItem_WithValidData_AddsItemToCart()
    {
        var createResult = Cart.Create(new UserId(Guid.NewGuid()));
        var cart = Assert.IsType<Cart>(createResult.Value);

        var addResult = cart.AddItem(
            new ProductId(Guid.NewGuid()),
            Money.Create(Currency.Usd, 15m)!,
            "https://cdn.example.com/2.png",
            2,
            "Description",
            "Name",
            new UserId(Guid.NewGuid()));

        Assert.True(addResult.IsSuccess);
        Assert.Equal(1, cart.Count);
        Assert.Single(cart.CartItems);
    }

    [Fact]
    public void ClearCart_WithExistingItems_ClearsItemsAndAddsDomainEvent()
    {
        var createResult = Cart.Create(new UserId(Guid.NewGuid()));
        var cart = Assert.IsType<Cart>(createResult.Value);
        var productId = new ProductId(Guid.NewGuid());

        cart.AddItem(
            productId,
            Money.Create(Currency.Usd, 20m)!,
            "https://cdn.example.com/3.png",
            1,
            "Test item",
            "Test",
            new UserId(Guid.NewGuid()));

        cart.ClearCart();

        Assert.Empty(cart.CartItems);
        var domainEvent = Assert.IsType<CartClearedDomainEvent>(Assert.Single(cart.DomainEvents));
        Assert.Equal(cart.Id, domainEvent.CartId);
        Assert.Single(domainEvent.CheckoutItems);
        Assert.Equal(productId, domainEvent.CheckoutItems[0].ProductId);
    }

    [Fact]
    public void PlaceOrder_WithItems_RaisesReservedEventForOrderAndEmptiesCart()
    {
        var cart = Cart.Create(new UserId(Guid.NewGuid())).Value!;
        var productId = new ProductId(Guid.NewGuid());
        var orderId = new OrderId(Guid.NewGuid());
        cart.AddItem(productId, Money.Create(Currency.Usd, 20m)!, "https://cdn.example.com/3.png", 3, "Test item", "Test", new UserId(Guid.NewGuid()));

        var result = cart.PlaceOrder(orderId);

        Assert.True(result.IsSuccess);
        Assert.Empty(cart.CartItems);
        var reserved = Assert.Single(cart.DomainEvents.OfType<CartProductsReservedDomainEvent>());
        Assert.Equal(orderId, reserved.OrderId);
        Assert.Equal(cart.Id, reserved.CartId);
        var item = Assert.Single(reserved.CheckoutItems);
        Assert.Equal(productId, item.ProductId);
        Assert.Equal(3, item.Quantity);
        Assert.Single(cart.DomainEvents.OfType<CartClearedDomainEvent>());
    }

    [Fact]
    public void PlaceOrder_WithEmptyCart_FailsWithoutRaisingEvents()
    {
        var cart = Cart.Create(new UserId(Guid.NewGuid())).Value!;

        var result = cart.PlaceOrder(new OrderId(Guid.NewGuid()));

        Assert.False(result.IsSuccess);
        Assert.Empty(cart.DomainEvents);
    }
}
