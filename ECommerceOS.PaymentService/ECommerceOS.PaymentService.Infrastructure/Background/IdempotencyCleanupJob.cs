using ECommerceOS.Shared.Idempotency;
using Quartz;

namespace ECommerceOS.PaymentService.Infrastructure.Background;

/// <summary>Deletes saved answers to old requests. After that, a repeat with the same key counts as a new request.</summary>
[DisallowConcurrentExecution]
public sealed class IdempotencyCleanupJob(IIdempotencyService requests, ILogger<IdempotencyCleanupJob> logger) : IJob
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    public Task Execute(IJobExecutionContext context) =>
        DeleteOldAsync(DateTimeOffset.UtcNow, context.CancellationToken);

    public async Task DeleteOldAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deleted = await requests.DeleteOlderThanAsync(now - KeepFor, cancellationToken);
        if (deleted > 0)
        {
            logger.LogInformation("Deleted {Count} saved request(s) older than {Days} days", deleted, KeepFor.TotalDays);
        }
    }
}
