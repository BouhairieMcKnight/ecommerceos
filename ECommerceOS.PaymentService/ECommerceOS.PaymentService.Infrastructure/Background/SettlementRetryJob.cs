using ECommerceOS.PaymentService.Application.Transactions.Command.ProcessPendingSettlements;
using Quartz;

namespace ECommerceOS.PaymentService.Infrastructure.Background;

/// <summary>
/// Finishes seller transfers and transfer reversals that failed earlier: a seller who was not yet
/// active, a Stripe outage, or a crash between recording and executing a money movement.
/// </summary>
[DisallowConcurrentExecution]
public sealed class SettlementRetryJob(ISender sender, ILogger<SettlementRetryJob> logger) : IJob
{
    public async Task Execute(IJobExecutionContext context)
    {
        var result = await sender.Send(new ProcessPendingSettlementsCommand(), context.CancellationToken);
        if (result is { IsSuccess: true, Value: > 0 })
        {
            logger.LogInformation("Retried settlement for {Count} transaction(s)", result.Value);
        }
    }
}
