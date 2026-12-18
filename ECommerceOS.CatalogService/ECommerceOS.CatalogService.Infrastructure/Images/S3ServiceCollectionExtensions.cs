using Microsoft.Extensions.Options;
using Amazon.S3;
using Amazon.S3.Util;
using Microsoft.AspNetCore.Builder;

namespace ECommerceOS.CatalogService.Infrastructure.Images;

public static class S3ServiceCollectionExtensions
{
    /// <summary>
    /// Registers S3 image storage. Credentials and region come from the default AWS chain:
    /// the ECS task role and AWS_REGION on AWS, or AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY / AWS_REGION locally.
    /// </summary>
    public static void AddS3ImageStorage(this WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<S3StorageOptions>()
            .Bind(builder.Configuration.GetSection(S3StorageOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.BucketName), "Storage:S3:BucketName is required")
            .ValidateOnStart();

        builder.Services.AddSingleton<IAmazonS3>(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<S3StorageOptions>>().Value;
            var config = new AmazonS3Config { ForcePathStyle = settings.ForcePathStyle };

            if (!string.IsNullOrWhiteSpace(settings.ServiceUrl))
            {
                config.ServiceURL = settings.ServiceUrl;
            }

            return new AmazonS3Client(config);
        });

        builder.Services.AddScoped<IBlobService, S3BlobService>();
        builder.Services.AddHostedService<S3BucketInitializer>();
    }
}

/// <summary>Creates the bucket in local development (LocalStack). On AWS the bucket is provisioned by CDK.</summary>
internal sealed class S3BucketInitializer(
    IAmazonS3 s3,
    IOptions<S3StorageOptions> options,
    ILogger<S3BucketInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.CreateBucketIfMissing)
        {
            return;
        }

        try
        {
            if (!await AmazonS3Util.DoesS3BucketExistV2Async(s3, settings.BucketName))
            {
                await s3.PutBucketAsync(settings.BucketName, cancellationToken);
                logger.LogInformation("Created S3 bucket {Bucket}", settings.BucketName);
            }
        }
        catch (AmazonS3Exception ex)
        {
            logger.LogWarning(ex, "Could not ensure S3 bucket {Bucket} exists", settings.BucketName);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
