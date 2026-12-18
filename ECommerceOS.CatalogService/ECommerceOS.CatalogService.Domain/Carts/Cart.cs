using ECommerceOS.Shared.DTOs;
using SharedCartId = ECommerceOS.Shared.ValueObjects.CartId;

namespace ECommerceOS.CatalogService.Domain.Carts;

public class Cart : AggregateRoot<SharedCartId>
{
    private readonly HashSet<CartItem> _cartItems = [];
    public IEnumerable<CartItem> CartItems => _cartItems.AsReadOnly();
    public int Count => _cartItems.Count();
    public UserId CustomerId { get; private set; }
    
    
    
    private Cart()
    {
    }

    public static Result<Cart> Create(UserId userId)
    {
        var id = new CartId(Guid.NewGuid());
        
        var cart = new Cart
        {
            Id = id,
            CustomerId = userId
        };
        
        return Result<Cart>.Success(cart);
    }

    public Result<Cart> AddItem(
        ProductId productId,
        Money price,
        string imageUrl,
        int quantity,
        string description,
        string name,
        UserId sellerId)
    {
        var cartItem = CartItem.Create(productId, Id, quantity, imageUrl, description, price, name, sellerId);

        if (_cartItems.Add(cartItem))
        {
            return Result<Cart>.Success(this);
        }

        return Result<Cart>.Failure(Error.Failure("Add Cart Item", "Item already in cart"));
    }

    /// <summary>Takes bought products out of the cart; anything added since stays.</summary>
    public void RemoveProducts(IReadOnlyCollection<ProductId> productIds)
    {
        _cartItems.RemoveWhere(item => productIds.Contains(item.ProductId));
    }

    public void ClearCart()
    {
        var checkoutDtos = _cartItems.Select(item => new CheckoutDto
        {
            ProductId = item.ProductId,
            Cost = item.Price,
            ImageUrl = item.ImageUrl,
            Description = item.Description,
            Name = item.Name,
            Quantity = item.Quantity,
            SellerId = item.SellerId
        }).ToList();
        
        _cartItems.Clear();
        
        AddDomainEvent(new CartClearedDomainEvent
        {
            CartId = Id,
            CheckoutItems =  checkoutDtos,
            OccurredOn = DateTimeOffset.UtcNow
        });
    }

    public Result<Cart> PlaceOrder(OrderId orderId)
    {
        if (_cartItems.Count == 0)
        {
            return Result<Cart>.Failure(Error.Conflict("Cart.Empty", "Cannot order an empty cart"));
        }

        var checkoutDtos = _cartItems.Select(item => new CheckoutDto
        {
            ProductId = item.ProductId,
            Cost = item.Price,
            ImageUrl = item.ImageUrl,
            Description = item.Description,
            Name = item.Name,
            Quantity = item.Quantity,
            SellerId = item.SellerId
        }).ToList();

        AddDomainEvent(new CartProductsReservedDomainEvent
        {
            CartId = Id,
            OrderId = orderId,
            CheckoutItems = checkoutDtos,
            OccurredOn = DateTimeOffset.UtcNow
        });

        ClearCart();
        return Result<Cart>.Success(this);
    }

    public void Checkout()
    {
        var checkoutDtos = _cartItems.Select(item => new CheckoutDto
        {
            ProductId = item.ProductId,
            Cost = item.Price,
            ImageUrl = item.ImageUrl,
            Description = item.Description,
            Name = item.Name,
            Quantity = item.Quantity,
            SellerId = item.SellerId
        }).ToList();
        
        AddDomainEvent(new CartCheckoutDomainEvent
        {
            CartId = Id,
            CheckoutItems =  checkoutDtos,
            CustomerId = CustomerId,
            OccurredOn = DateTimeOffset.UtcNow
        });
    }
}
