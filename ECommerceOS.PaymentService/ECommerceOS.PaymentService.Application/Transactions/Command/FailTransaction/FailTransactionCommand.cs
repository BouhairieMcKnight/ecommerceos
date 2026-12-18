namespace ECommerceOS.PaymentService.Application.Transactions.Command.FailTransaction;

/// <summary>
/// The provider reported that an uncaptured payment cannot complete (declined, or the authorization was cancelled or expired).
/// Cancels the transaction, which tells the order service to cancel the order.
/// </summary>
public sealed record FailTransactionCommand(TransactionId TransactionId, string Reason) : ICommand;

public sealed class FailTransactionCommandHandler(ITransactionRepository transactionRepository)
    : ICommandHandler<FailTransactionCommand>
{
    public async Task<Result> Handle(FailTransactionCommand request, CancellationToken cancellationToken)
    {
        var result = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken)
            .Bind(t => t.MarkFailed(request.Reason))
            .TapAsync(async t => await transactionRepository.UpdateAsync(t, cancellationToken));

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error!);
    }
}
