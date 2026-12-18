using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Transactions.Services;

/// <summary>
/// Executes the money movements a <see cref="Transaction"/> has recorded as owed:
/// transfers to sellers and reversals of earlier transfers.
/// Each call uses a deterministic idempotency key, so a retry after a crash never pays a seller twice.
/// The caller persists the transaction afterwards.
/// </summary>
public sealed class SettlementExecutor(
    IPayoutGateway payoutGateway,
    ISellerAccountRepository sellerAccountRepository,
    ILogger<SettlementExecutor> logger)
{
    public async Task ExecuteAsync(Transaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteTransfersAsync(transaction, cancellationToken);
        await ExecuteReversalsAsync(transaction, cancellationToken);
    }

    private async Task ExecuteTransfersAsync(Transaction transaction, CancellationToken cancellationToken)
    {
        var awaiting = transaction.SettlementsAwaitingTransfer.ToList();
        if (awaiting.Count == 0)
        {
            return;
        }

        var accounts = (await sellerAccountRepository.GetManyAsync(
                awaiting.Select(s => s.SellerId), cancellationToken))
            .ToDictionary(a => a.Id);

        foreach (var settlement in awaiting)
        {
            if (!accounts.TryGetValue(settlement.SellerId, out var account) || !account.CanReceiveFunds)
            {
                // Funds stay in the platform balance; the retry job transfers them once the seller is active again.
                transaction.MarkSettlementFailed(
                    settlement.SellerId,
                    SellerAccountErrors.CannotReceiveFunds(settlement.SellerId).Description);
                continue;
            }

            var amount = settlement.TransferableAmount;
            var result = await payoutGateway.TransferAsync(
                new SellerTransferRequest(
                    transaction.Id,
                    settlement.SellerId,
                    account.ExternalAccountId,
                    amount,
                    settlement.Currency,
                    IdempotencyKey: $"transfer-{settlement.Id:N}-{amount}"),
                cancellationToken);

            if (result.IsSuccess)
            {
                transaction.MarkSettlementTransferred(settlement.SellerId, result.Value!);
                logger.LogInformation(
                    "Transferred {Amount} {Currency} to seller {SellerId} for transaction {TransactionId}",
                    amount, settlement.Currency, settlement.SellerId, transaction.Id);
            }
            else
            {
                transaction.MarkSettlementFailed(settlement.SellerId, result.Error?.Description ?? "Transfer failed");
                logger.LogWarning(
                    "Transfer to seller {SellerId} for transaction {TransactionId} failed: {Reason}",
                    settlement.SellerId, transaction.Id, result.Error?.Description);
            }
        }
    }

    private async Task ExecuteReversalsAsync(Transaction transaction, CancellationToken cancellationToken)
    {
        foreach (var settlement in transaction.SettlementsAwaitingReversal.ToList())
        {
            var amount = settlement.ReversalPending;
            var result = await payoutGateway.ReverseTransferAsync(
                settlement.TransferId!,
                amount,
                idempotencyKey: $"reversal-{settlement.Id:N}-{settlement.AmountReversed}-{amount}",
                cancellationToken);

            if (result.IsSuccess)
            {
                transaction.MarkReversalCompleted(settlement.SellerId, amount);
                logger.LogInformation(
                    "Reversed {Amount} {Currency} from seller {SellerId} for transaction {TransactionId}",
                    amount, settlement.Currency, settlement.SellerId, transaction.Id);
            }
            else
            {
                // Stays pending; the retry job tries again.
                logger.LogWarning(
                    "Reversal of {Amount} from seller {SellerId} for transaction {TransactionId} failed: {Reason}",
                    amount, settlement.SellerId, transaction.Id, result.Error?.Description);
            }
        }
    }
}
