namespace ECommerceOS.PaymentService.Domain.Transactions;

/// <summary>
/// One seller's share of a captured buyer payment ("separate charges and transfers").
/// All amounts are in the currency's minor unit (cents).
/// </summary>
public class SellerSettlement : BaseEntity<Guid>
{
    public TransactionId TransactionId { get; private set; } = null!;
    public UserId SellerId { get; private set; } = null!;

    [MaxLength(3)]
    public string Currency { get; private set; } = string.Empty;

    /// <summary>What the buyer paid for this seller's items.</summary>
    public long GrossAmount { get; private set; }

    /// <summary>What the platform keeps.</summary>
    public long PlatformFee { get; private set; }

    /// <summary>What the seller is owed before refunds: <c>GrossAmount - PlatformFee</c>.</summary>
    public long NetAmount { get; private set; }

    /// <summary>Gross amount of this seller's items that has been refunded or charged back to the buyer.</summary>
    public long GrossRefunded { get; private set; }

    /// <summary>Total taken back from the seller's share because of refunds or lost disputes.</summary>
    public long AmountReversed { get; private set; }

    /// <summary>Part of <see cref="AmountReversed"/> that must still be pulled back from an already-made transfer.</summary>
    public long ReversalPending { get; private set; }

    [MaxLength(64)]
    public string? TransferId { get; private set; }

    public SettlementStatus Status { get; private set; }

    [MaxLength(512)]
    public string? FailureReason { get; private set; }

    public int Attempts { get; private set; }
    public DateTimeOffset? TransferredOn { get; private set; }

    public bool IsTransferred => TransferId is not null;

    /// <summary>What a not-yet-made transfer should send.</summary>
    public long TransferableAmount => Math.Max(0, NetAmount - AmountReversed);

    public bool AwaitingTransfer =>
        !IsTransferred && Status is SettlementStatus.Pending or SettlementStatus.Failed && TransferableAmount > 0;

    private SellerSettlement()
    {
    }

    internal static SellerSettlement Create(
        TransactionId transactionId,
        UserId sellerId,
        string currency,
        long grossAmount,
        long platformFee)
    {
        return new SellerSettlement
        {
            Id = Guid.NewGuid(),
            TransactionId = transactionId,
            SellerId = sellerId,
            Currency = currency,
            GrossAmount = grossAmount,
            PlatformFee = platformFee,
            NetAmount = grossAmount - platformFee,
            Status = SettlementStatus.Pending
        };
    }

    internal void MarkTransferred(string transferId, DateTimeOffset now)
    {
        TransferId = transferId;
        TransferredOn = now;
        FailureReason = null;
        Attempts++;
        Status = AmountReversed > 0 ? SettlementStatus.PartiallyReversed : SettlementStatus.Transferred;
    }

    internal void MarkFailed(string reason)
    {
        Attempts++;
        FailureReason = reason.Length > 512 ? reason[..512] : reason;
        Status = SettlementStatus.Failed;
    }

    /// <summary>Remaining gross that can still be refunded for this seller.</summary>
    internal long RefundableGross => GrossAmount - GrossRefunded;

    /// <summary>Seller's proportional share of a gross refund, so the platform also gives back its fee.</summary>
    internal long ReversalFor(long grossRefund)
    {
        if (GrossAmount == 0)
        {
            return 0;
        }

        var share = (long)Math.Round(grossRefund * (decimal)NetAmount / GrossAmount, MidpointRounding.AwayFromZero);
        return Math.Min(share, NetAmount - AmountReversed);
    }

    internal void ApplyReversal(long grossRefund, long reversal)
    {
        GrossRefunded += grossRefund;
        AmountReversed += reversal;

        if (IsTransferred)
        {
            ReversalPending += reversal;
            Status = AmountReversed >= NetAmount ? SettlementStatus.Reversed : SettlementStatus.PartiallyReversed;
        }
        else if (TransferableAmount == 0)
        {
            // Everything was refunded before the transfer was made: nothing to send.
            Status = SettlementStatus.Reversed;
        }
    }

    internal void MarkReversalCompleted(long amount)
    {
        ReversalPending = Math.Max(0, ReversalPending - amount);
    }
}

public enum SettlementStatus
{
    Pending,
    Transferred,
    PartiallyReversed,
    Reversed,
    Failed
}
