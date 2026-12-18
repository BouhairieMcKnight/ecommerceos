namespace ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;

public class UploadProductImagesCommandValidator : AbstractValidator<UploadProductImagesCommand>
{
    public UploadProductImagesCommandValidator(ICatalogRepository catalogRepository)
    {
        RuleFor(command => command.ProductId)
            .NotEmpty()
            .WithMessage("Product Id is required.");
        
        RuleFor(command => command)
            .Must(command => command.Files.Count == command.ImageNames.Count)
            .WithMessage("Files count must match image names count.");

        RuleFor(command => command.UserId)
            .NotNull()
            .WithMessage("User cannot be null");

        // The same answer for a missing product and someone else's, so it does not reveal which ids exist.
        RuleFor(command => command)
            .MustAsync(async (command, ct) =>
                await catalogRepository.VerifySellerProductAsync(command.ProductId, command.UserId!, ct))
            .When(command => command.UserId is not null && !command.IsAdmin)
            .WithMessage("Product not found");
    }
}
