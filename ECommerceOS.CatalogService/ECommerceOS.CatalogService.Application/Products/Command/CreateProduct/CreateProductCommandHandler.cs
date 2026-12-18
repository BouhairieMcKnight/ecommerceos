namespace ECommerceOS.CatalogService.Application.Products.Command.CreateProduct;

public class CreateProductCommandHandler(
    ISkuService skuService,
    IBlobService blobService,
    ICatalogRepository catalogRepository)
    : ICommandHandler<CreateProductCommand, CreateProductCommandResponse>
{
    public async Task<Result<CreateProductCommandResponse>> Handle(
        CreateProductCommand request,
        CancellationToken cancellationToken)
    {
        var product = skuService.GenerateSku(request.Description)
            .Bind(s => Product.Create(sellerId: request.SellerId!, price: request.Price, sku: s,
                name: request.ProductName,
                description: request.Description,
                quantity: request.Quantity));
            
        var result = await product
            .BindAsync(async p => await CreateUploadTargetsAsync(request.DirectImagesUpload, p, request.Filenames, blobService, cancellationToken))
            .Bind(targets => AttachImages(targets, product.Value!))
            .TapAsync(async o => await catalogRepository.AddAsync(o.Product, cancellationToken));

        return result.Match(
            success => Result<CreateProductCommandResponse>
                    .Success(CreateProductCommandResponse.Create(success.Product.Id, success.Targets)),
                Result<CreateProductCommandResponse>.Failure);
    }

    /// <summary>
    /// "Direct" means the images are sent to the upload endpoint afterwards, so no presigned targets are needed.
    /// Otherwise the client uploads straight to storage with the returned presigned URLs.
    /// </summary>
    private static async Task<Result<IReadOnlyList<ImageUploadTarget>>> CreateUploadTargetsAsync(
        bool direct, Product product, List<string> filenames, IBlobService blobService, CancellationToken cancellationToken)
    {
        if (direct || filenames.Count == 0)
        {
            return Result<IReadOnlyList<ImageUploadTarget>>.Success([]);
        }

        var targets = await blobService.CreateUploadTargetsAsync(product.Id.ToString(), filenames, cancellationToken);

        return targets.Count == filenames.Count
            ? Result<IReadOnlyList<ImageUploadTarget>>.Success(targets)
            : Result<IReadOnlyList<ImageUploadTarget>>.Failure(
                Error.Failure("Images.UploadTargets", "Could not create image upload URLs"));
    }

    private static Result<(Product Product, IReadOnlyList<ImageUploadTarget> Targets)> AttachImages(
        IReadOnlyList<ImageUploadTarget> targets, Product product)
    {
        var errors = targets.Select(target => product.UploadImage(target.PublicUrl))
            .Where(result => !result.IsSuccess)
            .Select(result => result.Error!)
            .ToArray();

        if (errors.Any())
        {
            return Result<(Product, IReadOnlyList<ImageUploadTarget>)>.Failure(errors);
        }

        return Result<(Product, IReadOnlyList<ImageUploadTarget>)>.Success((product, targets));
    }
}
