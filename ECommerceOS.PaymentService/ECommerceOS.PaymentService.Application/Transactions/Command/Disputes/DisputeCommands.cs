using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Transactions.Services;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.Disputes;

/// <summary>The buyer's bank opened a chargeback. The disputed funds are held by the provider until it closes.</summary>
public sealed record OpenDisputeCommand(TransactionId TransactionId, string DisputeId, long Amount) : ICommand;

/// <summary>
/// The dispute closed. When the platform lost, the disputed amount is taken back from the sellers in proportion
/// to their share (the seller bears the loss for their sale; the platform bears the dispute fee).
/// </summary>
public sealed record CloseDisputeCommand(TransactionId TransactionId, string DisputeId, bool Won) : ICommand;

public sealed class OpenDisputeCommandHandler(ITransactionRepository transactionRepository)
    : ICommandHandler<OpenDisputeCommand>
{
    public async Task<Result> Handle(OpenDisputeCommand request, CancellationToken cancellationToken)
    {
        var result = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken)
            .Bind(t => t.OpenDispute(request.DisputeId, request.Amount))
            .TapAsync(async t => await transactionRepository.UpdateAsync(t, cancellationToken));

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error!);
    }
}

public sealed class CloseDisputeCommandHandler(
    ITransactionRepository transactionRepository,
    SettlementExecutor settlementExecutor,
    IOptions<MarketplaceOptions> marketplaceOptions)
    : ICommandHandler<CloseDisputeCommand>
{
    public async Task<Result> Handle(CloseDisputeCommand request, CancellationToken cancellationToken)
    {
        var loaded = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result.Failure(loaded.Error!);
        }

        var transaction = loaded.Value!;

        var settlements = transaction.CreateSettlements(marketplaceOptions.Value.PlatformFeePercent);
        if (!settlements.IsSuccess)
        {
            return Result.Failure(settlements.Error!);
        }

        var closed = transaction.CloseDispute(request.DisputeId, request.Won);
        if (!closed.IsSuccess)
        {
            return Result.Failure(closed.Error!);
        }

        if (closed.Value is { } plan)
        {
            var applied = transaction.ApplyRefund(plan, request.DisputeId, RefundKind.Chargeback, "dispute_lost", null);
            if (!applied.IsSuccess)
            {
                return Result.Failure(applied.Error!);
            }
        }

        await transactionRepository.UpdateAsync(transaction, cancellationToken);
        await settlementExecutor.ExecuteAsync(transaction, cancellationToken);
        await transactionRepository.UpdateAsync(transaction, cancellationToken);

        return Result.Success();
    }
}
