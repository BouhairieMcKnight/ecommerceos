namespace ECommerceOS.CatalogService.Application.Common.Interfaces;

/// <summary>Product image storage (Amazon S3).</summary>
public interface IBlobService
{
    /// <summary>Uploads an image through the service and returns its public URL.</summary>
    Task<string> UploadImagesAsync(
        Stream stream, string folder, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pre-authorized upload targets so the client can PUT each file straight to storage
    /// without streaming it through the service. Upload URLs expire after a few minutes.
    /// </summary>
    Task<IReadOnlyList<ImageUploadTarget>> CreateUploadTargetsAsync(
        string folder, IEnumerable<string> fileNames, CancellationToken cancellationToken = default);
}

/// <param name="UploadUrl">HTTP PUT the file body here.</param>
/// <param name="PublicUrl">Where the image is served from once uploaded.</param>
public sealed record ImageUploadTarget(string FileName, string UploadUrl, string PublicUrl);
