using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Transactions.Services;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;

public sealed class RefundTransactionCommandHandler(
    ITransactionRepository transactionRepository,
    ITransactionService transactionService,
    SettlementExecutor settlementExecutor,
    IOptions<MarketplaceOptions> marketplaceOptions)
    : ICommandHandler<RefundTransactionCommand, RefundTransactionResponse>
{
    public async Task<Result<RefundTransactionResponse>> Handle(
        RefundTransactionCommand request,
        CancellationToken cancellationToken)
    {
        var loaded = await transactionRepository.GetByIdAsync(request.TransactionId, cancellationToken);
        if (!loaded.IsSuccess)
        {
            return Result<RefundTransactionResponse>.Failure(loaded.Error!);
        }

        var transaction = loaded.Value!;

        UserId? restrictToSeller;
        switch (request.RequesterRole)
        {
            case RefundRequesterRole.Admin:
                restrictToSeller = null;
                break;
            case RefundRequesterRole.Seller when request.RequestedBy is not null:
                restrictToSeller = request.RequestedBy;
                break;
            case RefundRequesterRole.Customer when request.RequestedBy == transaction.CustomerId
                                                   && request.ProductIds is null && request.Amount is null:
                restrictToSeller = null;
                break;
            default:
                return Result<RefundTransactionResponse>.Failure(TransactionErrors.Forbidden);
        }

        // A refund can arrive before the settlement step ran (e.g. webhook delay); plan against the same split.
        var settlements = transaction.CreateSettlements(marketplaceOptions.Value.PlatformFeePercent);
        if (!settlements.IsSuccess)
        {
            return Result<RefundTransactionResponse>.Failure(settlements.Error!);
        }

        var plan = transaction.PlanRefund(request.ProductIds, request.Amount, restrictToSeller);
        if (!plan.IsSuccess)
        {
            return Result<RefundTransactionResponse>.Failure(plan.Error!);
        }

        var refund = await transactionService.RefundAsync(
            transaction.Id,
            plan.Value!.Amount,
            idempotencyKey: request.ProviderIdempotencyKey ?? $"refund-{request.IdempotentCommandId:N}",
            request.Reason,
            cancellationToken);

        if (!refund.IsSuccess)
        {
            return Result<RefundTransactionResponse>.Failure(refund.Error!);
        }

        var applied = transaction.ApplyRefund(
            plan.Value, refund.Value!, RefundKind.Refund, request.Reason, request.RequestedBy);
        if (!applied.IsSuccess)
        {
            return Result<RefundTransactionResponse>.Failure(applied.Error!);
        }

        // Record the refund before pulling money back from sellers; failed reversals are retried by the job.
        await transactionRepository.UpdateAsync(transaction, cancellationToken);
        await settlementExecutor.ExecuteAsync(transaction, cancellationToken);
        await transactionRepository.UpdateAsync(transaction, cancellationToken);

        return Result<RefundTransactionResponse>.Success(new RefundTransactionResponse(
            refund.Value!,
            plan.Value.Amount,
            transaction.AmountRefunded,
            transaction.Status.ToString()));
    }
}
