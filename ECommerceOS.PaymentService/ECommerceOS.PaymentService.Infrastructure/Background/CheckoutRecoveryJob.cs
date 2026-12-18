using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.PaymentService.Infrastructure.StateMachines;
using MassTransit;
using Quartz;

namespace ECommerceOS.PaymentService.Infrastructure.Background;

/// <summary>
/// Continues checkouts whose command or answer was lost, usually because the service stopped in between.
/// The saga itself decides what to send again.
/// </summary>
[DisallowConcurrentExecution]
public sealed class CheckoutRecoveryJob(PaymentDbContext dbContext, IBus bus, ILogger<CheckoutRecoveryJob> logger) : IJob
{
    private const int BatchSize = 100;

    public Task Execute(IJobExecutionContext context) => ResumeDueAsync(DateTimeOffset.UtcNow, context.CancellationToken);

    public async Task ResumeDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var due = await dbContext.Set<CheckoutState>().AsNoTracking()
            .Where(saga => saga.NextAttemptAt != null && saga.NextAttemptAt <= now)
            .OrderBy(saga => saga.NextAttemptAt)
            .Select(saga => new { saga.CorrelationId, saga.CurrentState })
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var saga in due)
        {
            logger.LogWarning("Resuming checkout {CheckoutId}, which got no answer in state {State}",
                saga.CorrelationId, saga.CurrentState);
            await bus.Publish(new ResumePaymentCheckout(saga.CorrelationId), cancellationToken);
        }
    }
}
