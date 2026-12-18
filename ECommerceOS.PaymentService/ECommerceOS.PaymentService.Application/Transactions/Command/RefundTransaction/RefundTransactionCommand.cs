namespace ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;

/// <summary>
/// Refunds part or all of a captured transaction to the buyer and takes the matching share back from the sellers.
/// <list type="bullet">
/// <item>An admin may refund any item or amount.</item>
/// <item>A seller may refund only their own items in the transaction.</item>
/// <item>The buyer may refund the whole transaction (cancelling after capture); see <see cref="CancelTransaction.CancelTransactionCommand"/>.</item>
/// </list>
/// Give <see cref="ProductIds"/> to refund specific items, <see cref="Amount"/> (minor units) for a partial amount, or neither for everything.
/// </summary>
public sealed record RefundTransactionCommand : ICommand<RefundTransactionResponse>, IIdempotentCommand
{
    public required Guid IdempotentCommandId { get; init; }
    public UserId? IdempotencyOwner => RequestedBy;
    public required TransactionId TransactionId { get; init; }
    public required UserId? RequestedBy { get; init; }
    public RefundRequesterRole RequesterRole { get; init; }
    public IReadOnlyCollection<ProductId>? ProductIds { get; init; }
    public long? Amount { get; init; }
    public string Reason { get; init; } = "requested_by_customer";

    /// <summary>Key sent to the payment provider; by default derived from <see cref="IdempotentCommandId"/>.</summary>
    public string? ProviderIdempotencyKey { get; init; }
}

public enum RefundRequesterRole
{
    Customer,
    Seller,
    Admin
}

public sealed record RefundTransactionResponse(
    string RefundId,
    long AmountRefunded,
    long TotalRefunded,
    string TransactionStatus);
