using Microsoft.AspNetCore.Http;

namespace ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;

/// <param name="UserId">Who is uploading: the product's seller, unless <paramref name="IsAdmin"/>.</param>
public record UploadProductImagesCommand(
    Guid IdempotentCommandId,
    IReadOnlyCollection<IFormFile> Files,
    ProductId ProductId,
    List<string> ImageNames,
    UserId? UserId,
    bool IsAdmin) : ICommand, IIdempotentCommand
{
    public UserId? IdempotencyOwner => UserId;
}
