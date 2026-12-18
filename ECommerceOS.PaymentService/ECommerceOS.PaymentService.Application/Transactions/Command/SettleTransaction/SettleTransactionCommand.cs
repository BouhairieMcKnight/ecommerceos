using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Transactions.Services;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.SettleTransaction;

/// <summary>
/// Runs after the buyer's payment is captured: marks the transaction captured (which confirms the order),
/// splits it into per-seller settlements minus the platform fee, and transfers each seller's share.
/// Idempotent, and safe to resend: the settlement retry job uses it to finish failed transfers and reversals.
/// </summary>
public sealed record SettleTransactionCommand(TransactionId TransactionId, long AmountCaptured) : ICommand;

public sealed class SettleTransactionCommandHandler(
    ITransactionRepository transactionRepository,
    SettlementExecutor settlementExecutor,
    IOptions<MarketplaceOptions> marketplaceOptions)
    : ICommandHandler<SettleTransactionCommand>
{
    public async Task<Result> Handle(SettleTransactionCommand request, CancellationToken cancellationToken)
    {
        var loaded = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result.Failure(loaded.Error!);
        }

        var transaction = loaded.Value!;

        var captured = transaction.MarkCaptured(request.AmountCaptured);
        if (!captured.IsSuccess)
        {
            return Result.Failure(captured.Error!);
        }

        var settlements = transaction.CreateSettlements(marketplaceOptions.Value.PlatformFeePercent);
        if (!settlements.IsSuccess)
        {
            return Result.Failure(settlements.Error!);
        }

        // Persist the captured state and settlement plan before any money moves, so a crash mid-transfer
        // leaves a record the retry job can finish.
        await transactionRepository.UpdateAsync(transaction, cancellationToken);

        await settlementExecutor.ExecuteAsync(transaction, cancellationToken);
        await transactionRepository.UpdateAsync(transaction, cancellationToken);

        return Result.Success();
    }
}
