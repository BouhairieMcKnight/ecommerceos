using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Transactions.Command.SettleTransaction;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.ProcessPendingSettlements;

/// <summary>Retries outstanding seller transfers and reversals. Returns how many transactions were attempted.</summary>
public sealed record ProcessPendingSettlementsCommand : ICommand<int>;

public sealed class ProcessPendingSettlementsCommandHandler(
    ITransactionRepository transactionRepository,
    ISender sender,
    IOptions<MarketplaceOptions> marketplaceOptions,
    ILogger<ProcessPendingSettlementsCommandHandler> logger)
    : ICommandHandler<ProcessPendingSettlementsCommand, int>
{
    public async Task<Result<int>> Handle(ProcessPendingSettlementsCommand request, CancellationToken cancellationToken)
    {
        var transactionIds = await transactionRepository.GetTransactionsNeedingSettlementAsync(
            marketplaceOptions.Value.SettlementBatchSize, cancellationToken);

        foreach (var transactionId in transactionIds)
        {
            var transaction = await transactionRepository.GetByIdAsync(transactionId, cancellationToken);
            if (!transaction.IsSuccess)
            {
                continue;
            }

            var result = await sender.Send(
                new SettleTransactionCommand(transactionId, transaction.Value!.CapturedAmount), cancellationToken);

            if (!result.IsSuccess)
            {
                logger.LogWarning("Settlement retry for {TransactionId} failed: {Reason}",
                    transactionId, result.Error?.Description);
            }
        }

        return Result<int>.Success(transactionIds.Count);
    }
}
