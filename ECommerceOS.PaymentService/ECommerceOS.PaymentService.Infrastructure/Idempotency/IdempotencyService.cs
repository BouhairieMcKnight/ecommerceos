using ECommerceOS.Shared.Idempotency;

namespace ECommerceOS.PaymentService.Infrastructure.Idempotency;

public class IdempotencyService(PaymentDbContext dbContext) : IIdempotencyService
{
    /// <summary>EnsureCreated does not alter existing tables, so MigrationService adds the column to older databases.</summary>
    public const string EnsureResponseColumnSql =
        """ALTER TABLE idempotent_requests ADD COLUMN IF NOT EXISTS response text NULL""";

    public async Task<bool> TryBeginAsync(Guid requestId, string requestName, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await dbContext.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO idempotent_requests (id, name, created_on_utc)
             VALUES ({requestId}, {requestName}, {now})
             ON CONFLICT DO NOTHING
             """, cancellationToken) == 1;
    }

    public Task<string?> GetResponseAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        dbContext.Set<IdempotentRequest>().Where(r => r.Id == requestId)
            .Select(r => r.Response).SingleOrDefaultAsync(cancellationToken);

    public Task CompleteAsync(Guid requestId, string response, CancellationToken cancellationToken = default) =>
        dbContext.Set<IdempotentRequest>().Where(r => r.Id == requestId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Response, response), cancellationToken);

    public Task ReleaseAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        dbContext.Set<IdempotentRequest>().Where(r => r.Id == requestId).ExecuteDeleteAsync(cancellationToken);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset time, CancellationToken cancellationToken = default) =>
        dbContext.Set<IdempotentRequest>().Where(r => r.CreatedOnUtc < time).ExecuteDeleteAsync(cancellationToken);
}
