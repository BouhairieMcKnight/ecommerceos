using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Transactions.Services;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.RecordExternalRefund;

/// <summary>
/// Records a refund made outside this service (e.g. from the Stripe dashboard) and takes the sellers' share back
/// in proportion. Refunds this service created are recorded by <see cref="RefundTransaction.RefundTransactionCommand"/>.
/// </summary>
public sealed record RecordExternalRefundCommand(
    TransactionId TransactionId,
    string RefundId,
    long Amount,
    string Reason) : ICommand;

public sealed class RecordExternalRefundCommandHandler(
    ITransactionRepository transactionRepository,
    SettlementExecutor settlementExecutor,
    IOptions<MarketplaceOptions> marketplaceOptions)
    : ICommandHandler<RecordExternalRefundCommand>
{
    public async Task<Result> Handle(RecordExternalRefundCommand request, CancellationToken cancellationToken)
    {
        var loaded = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result.Failure(loaded.Error!);
        }

        var transaction = loaded.Value!;
        if (transaction.Refunds.Any(r => r.Id == request.RefundId))
        {
            return Result.Success();
        }

        var settlements = transaction.CreateSettlements(marketplaceOptions.Value.PlatformFeePercent);
        if (!settlements.IsSuccess)
        {
            return Result.Failure(settlements.Error!);
        }

        var amount = Math.Min(request.Amount, transaction.RefundableAmount);
        if (amount <= 0)
        {
            return Result.Success();
        }

        var plan = transaction.PlanRefund(null, amount, null);
        if (!plan.IsSuccess)
        {
            return Result.Failure(plan.Error!);
        }

        var applied = transaction.ApplyRefund(plan.Value!, request.RefundId, RefundKind.Refund, request.Reason, null);
        if (!applied.IsSuccess)
        {
            return Result.Failure(applied.Error!);
        }

        await transactionRepository.UpdateAsync(transaction, cancellationToken);
        await settlementExecutor.ExecuteAsync(transaction, cancellationToken);
        await transactionRepository.UpdateAsync(transaction, cancellationToken);

        return Result.Success();
    }
}
