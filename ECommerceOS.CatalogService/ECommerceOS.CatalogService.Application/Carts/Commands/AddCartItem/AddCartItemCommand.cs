namespace ECommerceOS.CatalogService.Application.Carts.Commands.AddCartItem;

/// <summary>Price, name, description and seller come from the product, never from the caller.</summary>
public record AddCartItemCommand : ICommand<CartResponse>, IIdempotentCommand
{
    public UserId? UserId { get; init; }
    public required ProductId ProductId { get; init; }
    public required int Quantity  { get; init; }
    public required string ImageUrl  { get; init; }
    public Guid IdempotentCommandId { get; init; }
    public UserId? IdempotencyOwner => UserId;
}
