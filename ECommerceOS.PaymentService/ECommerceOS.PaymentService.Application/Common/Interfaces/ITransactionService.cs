using ECommerceOS.Shared.DTOs;

namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

public interface ITransactionService
{
    Task<string> CreateCheckoutAsync(
        UserId userId, IEnumerable<CheckoutDto> products, CancellationToken cancellationToken = default);

    Task<string> RefundCheckoutAsync(
        TransactionId transactionId,  CancellationToken cancellationToken = default);
    
    Task<Result<string>> CancelTransactionAsync(
        TransactionId transactionId,
        TransactionStatus status,
        CancellationToken cancellationToken = default);
    Task<string> GetTransactionStatusAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refunds <paramref name="amount"/> (minor units) of the buyer's charge. Returns the provider's refund id.
    /// Reusing <paramref name="idempotencyKey"/> returns the original refund instead of creating another.
    /// </summary>
    Task<Result<string>> RefundAsync(
        TransactionId transactionId,
        long amount,
        string idempotencyKey,
        string reason,
        CancellationToken cancellationToken = default);

    Task CapturePaymentAsync(TransactionId transactionId,
        long amount,
        Guid idempotencyKey,
        CancellationToken cancellationToken = default);
}
