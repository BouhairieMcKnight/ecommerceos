namespace ECommerceOS.PaymentService.Domain.Transactions;

public static class TransactionErrors
{
    public static readonly Error InvalidQuantity = Error.Validation(
        "Transaction.InvalidQuantity", "Quantity must be greater than zero");

    public static readonly Error NotFound = Error.NotFound("Transaction.NotFound", "Transaction not found");
    
    public static readonly Error NotValidTransaction = Error.Validation("Transaction.Validation",
        "transaction is not valid");
    
    public static readonly Error NotValidOperation = Error.Validation("Operation.Validation",
        "transaction operation is not valid");

    public static Error NotFoundByTransactionId(TransactionId transactionId) => Error.NotFound("Transaction.NotFoundByTransactionId",
        $"No transaction found associated with {transactionId}");

    public static readonly Error AlreadyCaptured = Error.Conflict("Transaction.AlreadyCaptured",
        "The payment was already captured; refund it instead of cancelling");

    public static readonly Error NotCaptured = Error.Conflict("Transaction.NotCaptured",
        "The payment has not been captured yet");

    public static readonly Error AlreadyRefunded = Error.Conflict("Transaction.AlreadyRefunded",
        "Nothing left to refund on this transaction");

    public static readonly Error SettlementPending = Error.Conflict("Transaction.SettlementPending",
        "Seller settlements have not been created yet");

    public static readonly Error InvalidAmount = Error.Validation("Transaction.InvalidAmount",
        "Amount must be greater than zero");

    public static readonly Error InvalidPlatformFee = Error.Validation("Transaction.InvalidPlatformFee",
        "Platform fee must be between 0 and 100 percent");

    public static readonly Error NoItems = Error.Validation("Transaction.NoItems",
        "Transaction has no line items");

    public static readonly Error NotSellerOfTransaction = Error.Validation("Transaction.NotSeller",
        "You did not sell any item in this transaction");

    public static readonly Error ProductNotRefundable = Error.Validation("Transaction.ProductNotRefundable",
        "One or more products are not part of this transaction or are not yours to refund");

    public static readonly Error Forbidden = Error.Validation("Transaction.Forbidden",
        "You are not allowed to perform this operation on this transaction");

    public static Error RefundExceedsRefundable(long refundable) => Error.Validation("Transaction.RefundTooLarge",
        $"Refund exceeds the refundable amount of {refundable} (minor units)");

    public static Error SettlementNotFound(UserId sellerId) => Error.NotFound("Transaction.SettlementNotFound",
        $"No settlement for seller {sellerId}");

    public static Error DisputeNotFound(string disputeId) => Error.NotFound("Transaction.DisputeNotFound",
        $"Dispute {disputeId} is not open on this transaction");
}
