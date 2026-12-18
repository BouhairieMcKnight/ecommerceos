namespace ECommerceOS.CatalogService.Application.Carts.Commands.AddCartItem;

public class AddCartItemCommandValidator : AbstractValidator<AddCartItemCommand>
{
    public AddCartItemCommandValidator(ICartService cartService)
    {
        RuleFor(c => c.UserId)
            .NotEmpty()
            .NotNull()
            .WithMessage("User Id cannot be null");

        // A negative quantity would pass the stock check and lower the total.
        RuleFor(c => c.Quantity)
            .GreaterThan(0)
            .WithMessage("Quantity must be greater than 0");

        RuleFor(c => c)
            .NotEmpty()
            .NotNull()
            .MustAsync(async (c, ct) => 
                await cartService.CheckProductStock(c.ProductId, c.Quantity, ct))
            .WithMessage("Product amount is not available");
    }
}