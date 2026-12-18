namespace ECommerceOS.CatalogService.Application.Products.Command.CreateProduct;

public record CreateProductCommand(
    string ProductName,
    string Description,
    Money Price,
    bool DirectImagesUpload,
    UserId? SellerId,
    int Quantity,
    List<string> Filenames
) : ICommand<CreateProductCommandResponse>;

/// <param name="ImageUploads">
/// One presigned upload per requested file name: PUT the image to <c>UploadUrl</c>;
/// the product already references <c>PublicUrl</c>. Empty when images are uploaded through the API instead.
/// </param>
public record CreateProductCommandResponse(ProductId ProductId, IReadOnlyList<ImageUploadTarget> ImageUploads)
{
    public static CreateProductCommandResponse Create(ProductId productId, IReadOnlyList<ImageUploadTarget> imageUploads)
    {
        return new(productId, imageUploads);
    }
};
