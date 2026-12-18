namespace ECommerceOS.CatalogService.Infrastructure.Images;

/// <summary>Bound from "Storage:S3".</summary>
public sealed class S3StorageOptions
{
    public const string SectionName = "Storage:S3";

    public string BucketName { get; set; } = string.Empty;

    /// <summary>Key prefix for product images.</summary>
    public string KeyPrefix { get; set; } = "products";

    /// <summary>
    /// Base URL images are served from, e.g. the CloudFront distribution in front of the bucket.
    /// When empty, the S3 object URL is used.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Custom endpoint, e.g. LocalStack in local development. Empty on AWS.</summary>
    public string ServiceUrl { get; set; } = string.Empty;

    /// <summary>Path-style addressing, needed by LocalStack.</summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>Create the bucket at startup (local development only; on AWS the bucket comes from CDK).</summary>
    public bool CreateBucketIfMissing { get; set; }

    public int UploadUrlExpiryMinutes { get; set; } = 10;
}
