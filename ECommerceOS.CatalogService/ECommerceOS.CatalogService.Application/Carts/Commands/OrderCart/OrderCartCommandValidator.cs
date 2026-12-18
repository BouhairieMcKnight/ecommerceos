namespace ECommerceOS.CatalogService.Application.Carts.Commands.OrderCart;

public class OrderCartCommandValidator : AbstractValidator<OrderCartCommand>
{
    public OrderCartCommandValidator()
    {
        RuleFor(command => command.OrderId)
            .NotNull()
            .WithMessage("OrderId is required");

        RuleFor(command => command.CartId)
            .NotNull()
            .WithMessage("CartId is required");
    }
}
