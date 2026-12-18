namespace ECommerceOS.PaymentService.Domain.Transactions;

/// <summary>
/// A money movement back to the buyer: a refund, or a dispute the platform lost (chargeback).
/// <see cref="BaseEntity{TId}.Id"/> is the provider's reference (refund or dispute id), which makes recording idempotent.
/// </summary>
public class TransactionRefund : BaseEntity<string>
{
    public TransactionId TransactionId { get; private set; } = null!;

    /// <summary>Minor units (cents).</summary>
    public long Amount { get; private set; }

    public RefundKind Kind { get; private set; }

    [MaxLength(256)]
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Who asked for it; null when it came from the provider (dashboard refund, dispute).</summary>
    public UserId? RequestedBy { get; private set; }

    public DateTimeOffset CreatedOn { get; private set; }

    private TransactionRefund()
    {
    }

    internal static TransactionRefund Create(
        string reference,
        TransactionId transactionId,
        long amount,
        RefundKind kind,
        string reason,
        UserId? requestedBy,
        DateTimeOffset now)
    {
        return new TransactionRefund
        {
            Id = reference,
            TransactionId = transactionId,
            Amount = amount,
            Kind = kind,
            Reason = reason.Length > 256 ? reason[..256] : reason,
            RequestedBy = requestedBy,
            CreatedOn = now
        };
    }
}

public enum RefundKind
{
    Refund,
    Chargeback
}

public sealed record RefundAllocation(UserId SellerId, long GrossAmount, long SellerReversal);

/// <summary>How a refund of <see cref="Amount"/> is split between the sellers of a transaction.</summary>
public sealed record RefundPlan(long Amount, IReadOnlyList<RefundAllocation> Allocations, bool IsFullRefund);
