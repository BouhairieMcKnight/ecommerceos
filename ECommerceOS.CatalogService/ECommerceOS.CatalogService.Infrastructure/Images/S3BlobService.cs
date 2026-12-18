using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;

namespace ECommerceOS.CatalogService.Infrastructure.Images;

/// <summary>Stores product images in one S3 bucket under <c>{KeyPrefix}/{productId}/{fileName}</c>.</summary>
public sealed partial class S3BlobService(IAmazonS3 s3, IOptions<S3StorageOptions> options) : IBlobService
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif"
    };

    public async Task<string> UploadImagesAsync(
        Stream stream, string folder, string fileName, CancellationToken cancellationToken = default)
    {
        var key = BuildKey(folder, fileName);

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = options.Value.BucketName,
            Key = key,
            InputStream = stream,
            ContentType = ContentTypeFor(fileName),
            AutoCloseStream = false
        }, cancellationToken);

        return PublicUrl(key);
    }

    public async Task<IReadOnlyList<ImageUploadTarget>> CreateUploadTargetsAsync(
        string folder, IEnumerable<string> fileNames, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var targets = new List<ImageUploadTarget>();

        foreach (var fileName in fileNames)
        {
            var key = BuildKey(folder, fileName);
            var uploadUrl = await s3.GetPreSignedURLAsync(new GetPreSignedUrlRequest
            {
                BucketName = settings.BucketName,
                Key = key,
                Verb = HttpVerb.PUT,
                // The client must send this exact Content-Type header with the PUT.
                ContentType = ContentTypeFor(fileName),
                Expires = DateTime.UtcNow.AddMinutes(settings.UploadUrlExpiryMinutes)
            });

            targets.Add(new ImageUploadTarget(fileName, uploadUrl, PublicUrl(key)));
        }

        return targets;
    }

    private string BuildKey(string folder, string fileName)
    {
        var safeName = UnsafeKeyCharacters().Replace(Path.GetFileName(fileName), "-");
        var safeFolder = UnsafeKeyCharacters().Replace(folder, "-");
        return $"{options.Value.KeyPrefix.Trim('/')}/{safeFolder}/{safeName}";
    }

    private string PublicUrl(string key)
    {
        var settings = options.Value;

        if (!string.IsNullOrWhiteSpace(settings.PublicBaseUrl))
        {
            return $"{settings.PublicBaseUrl.TrimEnd('/')}/{key}";
        }

        if (!string.IsNullOrWhiteSpace(settings.ServiceUrl))
        {
            return $"{settings.ServiceUrl.TrimEnd('/')}/{settings.BucketName}/{key}";
        }

        var region = s3.Config.RegionEndpoint?.SystemName ?? "us-east-1";
        return $"https://{settings.BucketName}.s3.{region}.amazonaws.com/{key}";
    }

    private static string ContentTypeFor(string fileName) =>
        ContentTypes.GetValueOrDefault(Path.GetExtension(fileName), "application/octet-stream");

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeKeyCharacters();
}
