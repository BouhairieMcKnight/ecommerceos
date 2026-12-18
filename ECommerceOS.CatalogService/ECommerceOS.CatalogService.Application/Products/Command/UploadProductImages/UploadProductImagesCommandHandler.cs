using Microsoft.AspNetCore.Http;

namespace ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;

public class UploadProductImagesCommandHandler(
    IBlobService blobService,
    ICatalogRepository catalogRepository,
    ICacheService cacheService)
    : ICommandHandler<UploadProductImagesCommand>
{
    public async Task<Result> Handle(
        UploadProductImagesCommand request,
        CancellationToken cancellationToken)
    {
        var product = await catalogRepository.GetByIdAsync(request.ProductId, cancellationToken);
        var result = await product.BindAsync(p => BatchUploadImagesAsync(
                p,
                request.Files,
                request.ImageNames,
                cancellationToken))
            .TapAsync(async p =>
            {
                await catalogRepository.UpdateAsync(p, cancellationToken);
                await cacheService.RemoveAsync(nameof(Product), cancellationToken);
            });
        
        return result.Match(
            success => Result.Success(),
            Result.Failure);
    }

    private async Task<Result<Product>> BatchUploadImagesAsync(
        Product product,
        IReadOnlyCollection<IFormFile> files,
        List<string> fileNames,
        CancellationToken cancellationToken)
    {
        // WhenAll keeps the order of the files, so the images are stored in the order they were sent.
        var urls = await Task.WhenAll(files.Zip(fileNames).Select(async pair =>
        {
            var (file, fileName) = pair;
            await using var stream = file.OpenReadStream();
            return await blobService.UploadImagesAsync(stream, product.Id.ToString(),
                fileName, cancellationToken: cancellationToken);
        }));

        // Uploading a file name again replaces the stored file; the product already links to it.
        var errors = urls.Distinct()
            .Except(product.ImageUrls)
            .ToArray()
            .Select(product.UploadImage)
            .Where(result => !result.IsSuccess)
            .Select(result => result.Error)
            .Distinct()
            .ToArray();

        if (errors.Any())
        {
            return Result<Product>.Failure(errors!);
        }
        
        return Result<Product>.Success(product);
    }
}
