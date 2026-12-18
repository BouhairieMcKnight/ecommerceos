using System.Diagnostics.CodeAnalysis;

namespace ECommerceOS.PaymentService.Domain.Transactions;

/// <summary>
/// A buyer's payment for a (possibly multi-seller) cart.
/// The platform charges the buyer once, then settles each seller's share separately.
/// Amounts held as <see cref="long"/> are in the currency's minor unit (cents), as are <see cref="TransactionItem.Amount"/> values.
/// </summary>
public class Transaction : AggregateRoot<TransactionId>, IAuditableEntity
{
    private readonly HashSet<TransactionItem> _transactionItems = [];
    private readonly List<SellerSettlement> _sellerSettlements = [];
    private readonly List<TransactionRefund> _refunds = [];

    public IEnumerable<TransactionItem> TransactionItems => _transactionItems.AsReadOnly();
    public IReadOnlyList<SellerSettlement> SellerSettlements => _sellerSettlements.AsReadOnly();
    public IReadOnlyList<TransactionRefund> Refunds => _refunds.AsReadOnly();

    public OrderId OrderId { get; private set; } = null!;
    public TransactionMetadata TransactionMetadata { get; private set; } = null!;
    public Address ShippingAddress { get; private set; } = null!;

    public PaymentId CustomerPaymentId { get; private set; } = null!;
    public TransactionStatus Status { get; private set; }
    public UserId CustomerId { get; private set; } = null!;

    /// <summary>Amount actually taken from the buyer.</summary>
    public long CapturedAmount { get; private set; }

    /// <summary>Amount returned to the buyer through refunds.</summary>
    public long AmountRefunded { get; private set; }

    /// <summary>Amount lost to disputes (chargebacks).</summary>
    public long AmountChargedBack { get; private set; }

    [MaxLength(64)]
    public string? DisputeId { get; private set; }

    public long DisputedAmount { get; private set; }

    public DateTimeOffset CreatedOn { get; set; }
    public DateTimeOffset ModifiedOn { get; set; }

    public bool IsCaptured => Status.HasFlag(TransactionStatus.Completed);

    public bool IsDisputed => Status.HasFlag(TransactionStatus.Disputed);

    /// <summary>What can still be given back to the buyer.</summary>
    public long RefundableAmount => Math.Max(0, CapturedAmount - AmountRefunded - AmountChargedBack);

    /// <summary>Sum of the line totals, in minor units.</summary>
    public long ItemsTotal => _transactionItems.Sum(item => ToMinorUnits(item.Amount));

    public string Currency => _transactionItems.FirstOrDefault()?.Amount.CurrencyValue.Code.ToLowerInvariant() ?? "usd";

    private Transaction()
    {
    }

    private bool CreationActive([NotNullWhen(true)] out TransactionCreatedDomainEvent? @event)
    {
        var exists = domainEvents.FirstOrDefault(e => e is TransactionCreatedDomainEvent);

        if (exists is TransactionCreatedDomainEvent created)
        {
            @event = created;
            return true;
        }

        @event = null;
        return false;
    }

    public static Result<Transaction> Create(
        UserId customerId,
        string status,
        PaymentId paymentId,
        Address address,
        OrderId? orderId = null,
        TransactionId? transactionId = null)
    {
        if (!Enum.TryParse<TransactionStatus>(status, out var transactionStatus))
        {
            return Result<Transaction>.Failure(TransactionErrors.NotValidOperation);
        }

        transactionId ??= new TransactionId(Guid.NewGuid());
        // Generate once: the order saga correlates on this id, so the transaction and its event must agree.
        orderId ??= new OrderId(Guid.NewGuid());

        var transaction = new Transaction
        {
            Id = transactionId,
            CustomerId = customerId,
            Status = transactionStatus,
            CustomerPaymentId = paymentId,
            OrderId = orderId,
            ShippingAddress = address
        };

        transaction.AddDomainEvent(new TransactionCreatedDomainEvent
        {
            TransactionId = transactionId,
            CustomerPaymentId = paymentId,
            OrderId = orderId,
            Address = address,
            CustomerId = customerId,
            OccurredOn = DateTime.UtcNow
        });

        return Result<Transaction>.Success(transaction);
    }

    public Result<Transaction> CancelTransactionItems(TransactionItemId itemId)
    {
        return 1 != _transactionItems.RemoveWhere(t => t.Id == itemId) ?
            Result<Transaction>.Failure(TransactionErrors.NotValidOperation) :
            Result<Transaction>.Success(this);
    }

    public Result<Transaction> AddTransactionItem(
        UserId sellerId,
        ProductId productId,
        Money cost,
        int quantity)
    {
        if (quantity <= 0)
        {
            return Result<Transaction>.Failure(TransactionErrors.InvalidQuantity);
        }

        if (!CreationActive(out TransactionCreatedDomainEvent? @event))
        {
            return Result<Transaction>.Failure(TransactionErrors.NotValidOperation);
        }

        var item = TransactionItem.Create(sellerId, productId, Id, cost, quantity);

        _transactionItems.Add(item);
        @event.TransactionItems.Add(item);

        return Result<Transaction>.Success(this);
    }

    public Result<Transaction> ChangeTransactionStatus(string status)
    {
        if (!Enum.TryParse<TransactionStatus>(status, out var transactionStatus) ||
            (int)transactionStatus < ((Status.GetLatest()) << 1))
        {
            return Result<Transaction>.Failure(TransactionErrors.NotValidOperation);
        }

        Status |= transactionStatus;

        AddDomainEvent(new TransactionStatusChangedDomainEvent
        {
            TransactionId = Id,
            TransactionStatus = transactionStatus,
            CustomerPaymentId = CustomerPaymentId,
            OrderId = OrderId,
            CustomerId = CustomerId,
            OccurredOn = DateTime.UtcNow
        });

        return Result<Transaction>.Success(this);
    }

    /// <summary>
    /// Cancels an uncaptured transaction. A captured one has to be refunded instead
    /// (see <see cref="PlanRefund"/>), which the caller can detect through <see cref="IsCaptured"/>.
    /// </summary>
    public Result<Transaction> CancelTransaction(string reason)
    {
        if (Status.HasFlag(TransactionStatus.Refunded) ||
            Status.HasFlag(TransactionStatus.Refunding) ||
            Status.HasFlag(TransactionStatus.Cancelled))
        {
            return Result<Transaction>.Failure(TransactionErrors.NotValidOperation);
        }

        if (IsCaptured)
        {
            return Result<Transaction>.Failure(TransactionErrors.AlreadyCaptured);
        }

        Status |= TransactionStatus.Cancelled;

        AddDomainEvent(new TransactionStatusChangedDomainEvent
        {
            TransactionId = Id,
            TransactionStatus = Status,
            CustomerPaymentId = CustomerPaymentId,
            OrderId = OrderId,
            CustomerId = CustomerId,
            OccurredOn = DateTime.UtcNow
        });

        AddDomainEvent(new TransactionCancelledDomainEvent
        {
            TransactionId = Id,
            CustomerPaymentId = CustomerPaymentId,
            OrderId = OrderId,
            CustomerId = CustomerId,
            Reason = string.IsNullOrWhiteSpace(reason) ? "Cancelled" : reason,
            OccurredOn = DateTime.UtcNow
        });

        return Result<Transaction>.Success(this);
    }

    /// <summary>Records that the buyer's authorization was captured. Safe to call more than once.</summary>
    public Result<Transaction> MarkCaptured(long amountCaptured)
    {
        if (IsCaptured)
        {
            return Result<Transaction>.Success(this);
        }

        if (Status.HasFlag(TransactionStatus.Cancelled))
        {
            return Result<Transaction>.Failure(TransactionErrors.NotValidOperation);
        }

        if (amountCaptured <= 0)
        {
            return Result<Transaction>.Failure(TransactionErrors.InvalidAmount);
        }

        CapturedAmount = amountCaptured;
        Status |= TransactionStatus.Confirmed | TransactionStatus.Completed;

        AddDomainEvent(new TransactionConfirmedDomainEvent
        {
            TransactionId = Id,
            CustomerPaymentId = CustomerPaymentId,
            OrderId = OrderId,
            CustomerId = CustomerId,
            Address = ShippingAddress,
            Total = Money.Create(Currency.ToUpperInvariant(), amountCaptured)!,
            OccurredOn = DateTime.UtcNow
        });

        return Result<Transaction>.Success(this);
    }

    /// <summary>
    /// Splits the captured payment into one settlement per seller, keeping <paramref name="platformFeePercent"/>.
    /// Idempotent: once settlements exist they are returned as they are.
    /// </summary>
    public Result<IReadOnlyList<SellerSettlement>> CreateSettlements(decimal platformFeePercent)
    {
        if (!IsCaptured)
        {
            return Result<IReadOnlyList<SellerSettlement>>.Failure(TransactionErrors.NotCaptured);
        }

        if (_sellerSettlements.Count > 0)
        {
            return Result<IReadOnlyList<SellerSettlement>>.Success(SellerSettlements);
        }

        if (platformFeePercent is < 0 or > 100)
        {
            return Result<IReadOnlyList<SellerSettlement>>.Failure(TransactionErrors.InvalidPlatformFee);
        }

        if (_transactionItems.Count == 0)
        {
            return Result<IReadOnlyList<SellerSettlement>>.Failure(TransactionErrors.NoItems);
        }

        var currency = Currency;
        foreach (var group in _transactionItems.GroupBy(item => item.SellerId))
        {
            var gross = group.Sum(item => ToMinorUnits(item.Amount));
            var fee = (long)Math.Round(gross * platformFeePercent / 100m, MidpointRounding.AwayFromZero);
            _sellerSettlements.Add(SellerSettlement.Create(Id, group.Key, currency, gross, fee));
        }

        return Result<IReadOnlyList<SellerSettlement>>.Success(SellerSettlements);
    }

    public IEnumerable<SellerSettlement> SettlementsAwaitingTransfer =>
        _sellerSettlements.Where(s => s.AwaitingTransfer);

    public IEnumerable<SellerSettlement> SettlementsAwaitingReversal =>
        _sellerSettlements.Where(s => s is { IsTransferred: true, ReversalPending: > 0 });

    public Result<Transaction> MarkSettlementTransferred(UserId sellerId, string transferId)
    {
        var settlement = _sellerSettlements.FirstOrDefault(s => s.SellerId == sellerId);
        if (settlement is null)
        {
            return Result<Transaction>.Failure(TransactionErrors.SettlementNotFound(sellerId));
        }

        if (!settlement.IsTransferred)
        {
            settlement.MarkTransferred(transferId, DateTimeOffset.UtcNow);
            AddDomainEvent(new SellerSettlementTransferredDomainEvent
            {
                TransactionId = Id,
                SellerId = sellerId,
                TransferId = transferId,
                Amount = settlement.TransferableAmount,
                Currency = settlement.Currency,
                OccurredOn = DateTimeOffset.UtcNow
            });
        }

        return Result<Transaction>.Success(this);
    }

    public Result<Transaction> MarkSettlementFailed(UserId sellerId, string reason)
    {
        var settlement = _sellerSettlements.FirstOrDefault(s => s.SellerId == sellerId);
        if (settlement is null)
        {
            return Result<Transaction>.Failure(TransactionErrors.SettlementNotFound(sellerId));
        }

        settlement.MarkFailed(reason);
        return Result<Transaction>.Success(this);
    }

    public Result<Transaction> MarkReversalCompleted(UserId sellerId, long amount)
    {
        var settlement = _sellerSettlements.FirstOrDefault(s => s.SellerId == sellerId);
        if (settlement is null)
        {
            return Result<Transaction>.Failure(TransactionErrors.SettlementNotFound(sellerId));
        }

        settlement.MarkReversalCompleted(amount);
        return Result<Transaction>.Success(this);
    }

    /// <summary>
    /// Works out how a refund is split between sellers.
    /// <list type="bullet">
    /// <item><paramref name="productIds"/> given: refund exactly those line items.</item>
    /// <item><paramref name="amount"/> given: refund that amount, spread across sellers in proportion to what is still refundable.</item>
    /// <item>Neither: refund everything that is still refundable.</item>
    /// </list>
    /// <paramref name="restrictToSeller"/> limits the refund to one seller's items (a seller refunding their own sale).
    /// Requires settlements to exist (see <see cref="CreateSettlements"/>).
    /// </summary>
    public Result<RefundPlan> PlanRefund(
        IReadOnlyCollection<ProductId>? productIds,
        long? amount,
        UserId? restrictToSeller)
    {
        if (!IsCaptured)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.NotCaptured);
        }

        if (_sellerSettlements.Count == 0)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.SettlementPending);
        }

        var remaining = RefundableAmount;
        if (remaining <= 0)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.AlreadyRefunded);
        }

        var settlements = restrictToSeller is null
            ? _sellerSettlements.ToList()
            : _sellerSettlements.Where(s => s.SellerId == restrictToSeller).ToList();

        if (settlements.Count == 0)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.NotSellerOfTransaction);
        }

        Dictionary<UserId, long> grossBySeller;

        if (productIds is { Count: > 0 })
        {
            var items = _transactionItems.Where(item => productIds.Contains(item.ProductId)).ToList();
            var foundProducts = items.Select(item => item.ProductId).ToHashSet();

            if (productIds.Any(id => !foundProducts.Contains(id)) ||
                items.Any(item => settlements.All(s => s.SellerId != item.SellerId)))
            {
                return Result<RefundPlan>.Failure(TransactionErrors.ProductNotRefundable);
            }

            grossBySeller = items
                .GroupBy(item => item.SellerId)
                .ToDictionary(g => g.Key, g => g.Sum(item => ToMinorUnits(item.Amount)));

            foreach (var (sellerId, gross) in grossBySeller)
            {
                if (gross > settlements.First(s => s.SellerId == sellerId).RefundableGross)
                {
                    return Result<RefundPlan>.Failure(TransactionErrors.AlreadyRefunded);
                }
            }
        }
        else
        {
            var refundableInScope = settlements.Sum(s => s.RefundableGross);
            var target = amount ?? refundableInScope;

            if (target <= 0)
            {
                return Result<RefundPlan>.Failure(TransactionErrors.InvalidAmount);
            }

            if (target > refundableInScope)
            {
                return Result<RefundPlan>.Failure(TransactionErrors.RefundExceedsRefundable(refundableInScope));
            }

            grossBySeller = Allocate(target, settlements);
        }

        var total = grossBySeller.Values.Sum();
        if (total <= 0)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.InvalidAmount);
        }

        if (total > remaining)
        {
            return Result<RefundPlan>.Failure(TransactionErrors.RefundExceedsRefundable(remaining));
        }

        var allocations = grossBySeller
            .Where(pair => pair.Value > 0)
            .Select(pair =>
            {
                var settlement = _sellerSettlements.First(s => s.SellerId == pair.Key);
                return new RefundAllocation(pair.Key, pair.Value, settlement.ReversalFor(pair.Value));
            })
            .ToList();

        return Result<RefundPlan>.Success(new RefundPlan(total, allocations, total == remaining));
    }

    /// <summary>
    /// Records a refund (or lost dispute) that the provider has already executed.
    /// Recording the same <paramref name="reference"/> twice is a no-op.
    /// </summary>
    public Result<Transaction> ApplyRefund(
        RefundPlan plan,
        string reference,
        RefundKind kind,
        string reason,
        UserId? requestedBy)
    {
        if (_refunds.Any(r => r.Id == reference))
        {
            return Result<Transaction>.Success(this);
        }

        if (plan.Amount > RefundableAmount)
        {
            return Result<Transaction>.Failure(TransactionErrors.RefundExceedsRefundable(RefundableAmount));
        }

        foreach (var allocation in plan.Allocations)
        {
            _sellerSettlements
                .First(s => s.SellerId == allocation.SellerId)
                .ApplyReversal(allocation.GrossAmount, allocation.SellerReversal);
        }

        var now = DateTimeOffset.UtcNow;
        _refunds.Add(TransactionRefund.Create(reference, Id, plan.Amount, kind, reason, requestedBy, now));

        if (kind == RefundKind.Refund)
        {
            AmountRefunded += plan.Amount;
        }
        else
        {
            AmountChargedBack += plan.Amount;
        }

        if (RefundableAmount == 0)
        {
            Status |= TransactionStatus.Refunded;
        }

        AddDomainEvent(new TransactionRefundedDomainEvent
        {
            TransactionId = Id,
            CustomerPaymentId = CustomerPaymentId,
            OrderId = OrderId,
            CustomerId = CustomerId,
            Address = ShippingAddress,
            Amount = plan.Amount,
            Kind = kind,
            IsFullRefund = RefundableAmount == 0,
            RefundedProducts = _transactionItems
                .Where(item => plan.Allocations.Any(a => a.SellerId == item.SellerId))
                .ToList(),
            Reason = reason,
            OccurredOn = now
        });

        return Result<Transaction>.Success(this);
    }

    public Result<Transaction> OpenDispute(string disputeId, long amount)
    {
        if (!IsCaptured)
        {
            return Result<Transaction>.Failure(TransactionErrors.NotCaptured);
        }

        DisputeId = disputeId;
        DisputedAmount = amount;
        Status |= TransactionStatus.Disputed;

        AddDomainEvent(new TransactionDisputedDomainEvent
        {
            TransactionId = Id,
            CustomerId = CustomerId,
            OrderId = OrderId,
            DisputeId = disputeId,
            Amount = amount,
            OccurredOn = DateTimeOffset.UtcNow
        });

        return Result<Transaction>.Success(this);
    }

    /// <summary>
    /// Closes the open dispute. When it was lost, returns the plan that takes the disputed amount back from
    /// the sellers (the caller executes reversals, then calls <see cref="ApplyRefund"/> with <see cref="RefundKind.Chargeback"/>).
    /// </summary>
    public Result<RefundPlan?> CloseDispute(string disputeId, bool won)
    {
        if (DisputeId != disputeId)
        {
            return Result<RefundPlan?>.Failure(TransactionErrors.DisputeNotFound(disputeId));
        }

        Status &= ~TransactionStatus.Disputed;

        if (won || _refunds.Any(r => r.Id == disputeId))
        {
            return Result<RefundPlan?>.Success(null);
        }

        var amount = Math.Min(DisputedAmount, RefundableAmount);
        if (amount <= 0)
        {
            return Result<RefundPlan?>.Success(null);
        }

        var plan = PlanRefund(null, amount, null);
        return plan.IsSuccess
            ? Result<RefundPlan?>.Success(plan.Value)
            : Result<RefundPlan?>.Failure(plan.Error!);
    }

    /// <summary>
    /// Records a provider-reported failure (payment declined, authorization expired) on an uncaptured transaction.
    /// </summary>
    public Result<Transaction> MarkFailed(string reason)
    {
        if (IsCaptured || Status.HasFlag(TransactionStatus.Cancelled))
        {
            return Result<Transaction>.Success(this);
        }

        return CancelTransaction(reason);
    }

    /// <summary>Splits <paramref name="target"/> across sellers by what each can still refund, without losing cents to rounding.</summary>
    private static Dictionary<UserId, long> Allocate(long target, IReadOnlyList<SellerSettlement> settlements)
    {
        var refundable = settlements.Sum(s => s.RefundableGross);
        var result = settlements.ToDictionary(s => s.SellerId, _ => 0L);
        if (refundable <= 0)
        {
            return result;
        }

        var shares = settlements
            .Select(s =>
            {
                var exact = target * (decimal)s.RefundableGross / refundable;
                return (s.SellerId, Floor: (long)Math.Floor(exact), Remainder: exact - Math.Floor(exact), Cap: s.RefundableGross);
            })
            .ToList();

        foreach (var share in shares)
        {
            result[share.SellerId] = share.Floor;
        }

        var leftover = target - shares.Sum(s => s.Floor);
        foreach (var share in shares.OrderByDescending(s => s.Remainder))
        {
            if (leftover == 0)
            {
                break;
            }

            if (result[share.SellerId] < share.Cap)
            {
                result[share.SellerId]++;
                leftover--;
            }
        }

        return result;
    }

    private static long ToMinorUnits(Money money) =>
        (long)Math.Round(money.Amount, MidpointRounding.AwayFromZero);
}
