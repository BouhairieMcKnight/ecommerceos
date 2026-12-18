using ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.CancelTransaction;

/// <summary>
/// Before capture: voids the buyer's authorization. After capture: refunds the whole transaction
/// through <see cref="RefundTransactionCommand"/>, which also takes the sellers' shares back.
/// </summary>
public class CancelTransactionCommandHandler(
    ITransactionRepository transactionRepository,
    ITransactionService transactionService,
    ISender sender)
    : ICommandHandler<CancelTransactionCommand, string>
{
    public async Task<Result<string>> Handle(
        CancelTransactionCommand request,
        CancellationToken cancellationToken)
    {
        var loaded = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result<string>.Failure(loaded.Error!);
        }

        var transaction = loaded.Value!;

        // The checkout repeats this command when the answer got lost, so finished work counts as success.
        if (transaction.IsCaptured ? transaction.RefundableAmount == 0 : transaction.Status.HasFlag(TransactionStatus.Cancelled))
        {
            return Result<string>.Success(transaction.Status.ToString());
        }

        if (transaction.IsCaptured)
        {
            var refund = await sender.Send(new RefundTransactionCommand
            {
                // A new id per attempt, so an attempt that failed halfway can be repeated. The provider key stays the
                // same: Stripe then returns the first refund instead of making another, and its id is recorded once.
                IdempotentCommandId = Guid.NewGuid(),
                ProviderIdempotencyKey = $"cancel-{transaction.Id.Value:N}-{transaction.RefundableAmount}",
                TransactionId = request.TransactionId,
                RequestedBy = request.CustomerId,
                RequesterRole = RefundRequesterRole.Customer,
                Reason = string.IsNullOrWhiteSpace(request.Reason) ? "requested_by_customer" : request.Reason
            }, cancellationToken);

            return refund.Match(
                success => Result<string>.Success(success.TransactionStatus),
                Result<string>.Failure);
        }

        var result = await loaded
            .Bind(t => t.CancelTransaction(request.Reason))
            .BindAsync(async t =>
            {
                var cancelled = await transactionService.CancelTransactionAsync(t.Id, t.Status, cancellationToken);
                return cancelled.IsSuccess ?
                    Result<Transaction>.Success(t) :
                    Result<Transaction>.Failure(cancelled.Error!);
            })
            .TapAsync(async t => await transactionRepository.UpdateAsync(t, cancellationToken));

        return result.Match(
            success => Result<string>.Success(success.Status.ToString()),
            Result<string>.Failure);
    }
}
