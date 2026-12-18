using ECommerceOS.CatalogService.Domain.Carts;

namespace ECommerceOS.CatalogService.Application.Carts.Commands.AddCartItem;

public class AddCartItemCommandHandler(
    ICartRepository cartRepository,
    ICatalogRepository catalogRepository)
    : ICommandHandler<AddCartItemCommand, CartResponse>
{
    public async Task<Result<CartResponse>> Handle(AddCartItemCommand request, CancellationToken cancellationToken)
    {
        if (request.UserId is null)
        {
            return Result<CartResponse>.Failure(Error.Validation("Cart.UserId", "User Id is required"));
        }

        var loaded = await catalogRepository.GetByIdAsync(request.ProductId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result<CartResponse>.Failure(loaded.Error!);
        }

        var product = loaded.Value!;
        var cart = await cartRepository.GetByUserIdAsync(request.UserId, cancellationToken);
        var isNew = !cart.IsSuccess;

        var result = await (isNew ? Cart.Create(request.UserId) : cart)
            .Bind(c => c.AddItem(
                product.Id,
                product.Price,
                request.ImageUrl,
                request.Quantity,
                product.Description,
                product.Name,
                product.SellerId))
            .TapAsync(async c =>
            {
                if (isNew)
                {
                    await cartRepository.AddAsync(c, cancellationToken);
                }
                else
                {
                    await cartRepository.UpdateAsync(c, cancellationToken);
                }
            });

        return result.Match(
            c => Result<CartResponse>.Success(CartResponse.From(c)),
            Result<CartResponse>.Failure);
    }
}
