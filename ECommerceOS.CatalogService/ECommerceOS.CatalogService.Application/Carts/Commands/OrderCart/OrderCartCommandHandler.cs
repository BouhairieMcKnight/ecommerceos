namespace ECommerceOS.CatalogService.Application.Carts.Commands.OrderCart;

public class OrderCartCommandHandler(ICartRepository cartRepository)
    : ICommandHandler<OrderCartCommand>
{
    public async Task<Result> Handle(OrderCartCommand request, CancellationToken cancellationToken)
    {
        var result = await cartRepository.GetByIdAsync(request.CartId, cancellationToken)
            .Bind(cart => cart.PlaceOrder(request.OrderId))
            .TapAsync(async cart => await cartRepository.UpdateAsync(cart, cancellationToken));

        return result.Match(
            _ => Result.Success(),
            Result.Failure);
    }
}
