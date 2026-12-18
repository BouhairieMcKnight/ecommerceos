using ECommerceOS.PaymentService.Domain.Sellers;
using ECommerceOS.PaymentService.Domain.Transactions;
using ECommerceOS.Shared.ValueObjects;
using Xunit;

namespace ECommerceOS.PaymentService.Domain.Tests.Transactions;

/// <summary>Amounts are in cents, as everywhere in the payment domain.</summary>
public class MarketplaceSettlementTests
{
    private static readonly UserId SellerA = new(Guid.NewGuid());
    private static readonly UserId SellerB = new(Guid.NewGuid());
    private static readonly ProductId ProductA1 = new(Guid.NewGuid());
    private static readonly ProductId ProductA2 = new(Guid.NewGuid());
    private static readonly ProductId ProductB1 = new(Guid.NewGuid());

    [Fact]
    public void Create_WithoutOrderId_UsesSameOrderIdForTransactionAndEvent()
    {
        var transaction = Transaction.Create(
            new UserId(Guid.NewGuid()), nameof(TransactionStatus.Pending), new PaymentId(Guid.NewGuid()), Address()).Value!;

        var created = Assert.Single(transaction.DomainEvents.OfType<TransactionCreatedDomainEvent>());
        Assert.Equal(transaction.OrderId, created.OrderId);
    }

    [Fact]
    public void MarkCaptured_RaisesConfirmedEventForOrderSaga_AndIsIdempotent()
    {
        var transaction = CartWithTwoSellers();
        transaction.ClearDomainEvents();

        Assert.True(transaction.MarkCaptured(10_000).IsSuccess);
        Assert.True(transaction.MarkCaptured(10_000).IsSuccess);

        var confirmed = Assert.Single(transaction.DomainEvents.OfType<TransactionConfirmedDomainEvent>());
        Assert.Equal(transaction.OrderId, confirmed.OrderId);
        Assert.Equal(10_000m, confirmed.Total.Amount);
        Assert.True(transaction.IsCaptured);
    }

    [Fact]
    public void CreateSettlements_SplitsBySellerAndKeepsPlatformFee()
    {
        var transaction = CapturedCart();

        var settlements = transaction.CreateSettlements(10m).Value!;

        Assert.Equal(2, settlements.Count);
        var a = settlements.Single(s => s.SellerId == SellerA);
        var b = settlements.Single(s => s.SellerId == SellerB);

        Assert.Equal(6_000, a.GrossAmount);
        Assert.Equal(600, a.PlatformFee);
        Assert.Equal(5_400, a.NetAmount);
        Assert.Equal(4_000, b.GrossAmount);
        Assert.Equal(400, b.PlatformFee);
        Assert.Equal(3_600, b.NetAmount);
        Assert.All(settlements, s => Assert.Equal("usd", s.Currency));
    }

    [Fact]
    public void CreateSettlements_IsIdempotent()
    {
        var transaction = CapturedCart();

        var first = transaction.CreateSettlements(10m).Value!;
        var second = transaction.CreateSettlements(25m).Value!;

        Assert.Equal(first.Select(s => s.Id), second.Select(s => s.Id));
        Assert.Equal(600, second.Single(s => s.SellerId == SellerA).PlatformFee);
    }

    [Fact]
    public void CreateSettlements_BeforeCapture_Fails()
    {
        var transaction = CartWithTwoSellers();

        var result = transaction.CreateSettlements(10m);

        Assert.False(result.IsSuccess);
        Assert.Equal(TransactionErrors.NotCaptured, result.Error);
    }

    [Fact]
    public void CreateSettlements_RoundsFeeToNearestCent()
    {
        var transaction = Cart((SellerA, ProductA1, 999));
        transaction.MarkCaptured(999);

        var settlement = Assert.Single(transaction.CreateSettlements(10m).Value!);

        Assert.Equal(100, settlement.PlatformFee); // 99.9 rounds to 100
        Assert.Equal(899, settlement.NetAmount);
    }

    [Fact]
    public void MarkSettlementTransferred_MovesSettlementOutOfTheRetryQueue()
    {
        var transaction = SettledCart();

        transaction.MarkSettlementTransferred(SellerA, "tr_a");

        var awaiting = Assert.Single(transaction.SettlementsAwaitingTransfer);
        Assert.Equal(SellerB, awaiting.SellerId);
        Assert.Equal(SettlementStatus.Transferred, transaction.SellerSettlements.Single(s => s.SellerId == SellerA).Status);
    }

    [Fact]
    public void MarkSettlementFailed_KeepsSettlementQueuedForRetry()
    {
        var transaction = SettledCart();

        transaction.MarkSettlementFailed(SellerA, "account restricted");

        var failed = transaction.SellerSettlements.Single(s => s.SellerId == SellerA);
        Assert.Equal(SettlementStatus.Failed, failed.Status);
        Assert.Equal(1, failed.Attempts);
        Assert.Contains(failed, transaction.SettlementsAwaitingTransfer);
    }

    [Fact]
    public void PlanRefund_ByProduct_RefundsOnlyThatItemAndReversesSellerShare()
    {
        var transaction = SettledCart();

        var plan = transaction.PlanRefund([ProductA2], null, null).Value!;

        Assert.Equal(2_000, plan.Amount);
        var allocation = Assert.Single(plan.Allocations);
        Assert.Equal(SellerA, allocation.SellerId);
        Assert.Equal(2_000, allocation.GrossAmount);
        Assert.Equal(1_800, allocation.SellerReversal); // seller's 90%; platform gives back its 10%
        Assert.False(plan.IsFullRefund);
    }

    [Fact]
    public void PlanRefund_SellerCannotRefundAnotherSellersItem()
    {
        var transaction = SettledCart();

        var result = transaction.PlanRefund([ProductB1], null, restrictToSeller: SellerA);

        Assert.False(result.IsSuccess);
        Assert.Equal(TransactionErrors.ProductNotRefundable, result.Error);
    }

    [Fact]
    public void PlanRefund_SellerWithoutItemsInTransaction_Fails()
    {
        var transaction = SettledCart();

        var result = transaction.PlanRefund(null, null, restrictToSeller: new UserId(Guid.NewGuid()));

        Assert.Equal(TransactionErrors.NotSellerOfTransaction, result.Error);
    }

    [Fact]
    public void PlanRefund_PartialAmount_SplitsProportionallyWithoutLosingCents()
    {
        var transaction = SettledCart();

        var plan = transaction.PlanRefund(null, 1_001, null).Value!;

        Assert.Equal(1_001, plan.Amount);
        Assert.Equal(1_001, plan.Allocations.Sum(a => a.GrossAmount));
        Assert.Equal(601, plan.Allocations.Single(a => a.SellerId == SellerA).GrossAmount);
        Assert.Equal(400, plan.Allocations.Single(a => a.SellerId == SellerB).GrossAmount);
    }

    [Fact]
    public void PlanRefund_MoreThanRefundable_Fails()
    {
        var transaction = SettledCart();

        var result = transaction.PlanRefund(null, 10_001, null);

        Assert.False(result.IsSuccess);
    }

    [Fact]
    public void ApplyRefund_BeforeTransfer_ReducesWhatTheSellerIsSent()
    {
        var transaction = SettledCart();
        var plan = transaction.PlanRefund([ProductA2], null, null).Value!;

        transaction.ApplyRefund(plan, "re_1", RefundKind.Refund, "damaged", null);

        var a = transaction.SellerSettlements.Single(s => s.SellerId == SellerA);
        Assert.Equal(5_400 - 1_800, a.TransferableAmount);
        Assert.Equal(0, a.ReversalPending);
        Assert.Equal(2_000, transaction.AmountRefunded);
        Assert.Equal(8_000, transaction.RefundableAmount);
    }

    [Fact]
    public void ApplyRefund_AfterTransfer_QueuesReversalUntilCompleted()
    {
        var transaction = SettledCart();
        transaction.MarkSettlementTransferred(SellerA, "tr_a");
        var plan = transaction.PlanRefund([ProductA2], null, null).Value!;

        transaction.ApplyRefund(plan, "re_1", RefundKind.Refund, "damaged", null);

        var a = transaction.SellerSettlements.Single(s => s.SellerId == SellerA);
        Assert.Equal(1_800, a.ReversalPending);
        Assert.Equal(SettlementStatus.PartiallyReversed, a.Status);
        Assert.Contains(a, transaction.SettlementsAwaitingReversal);

        transaction.MarkReversalCompleted(SellerA, 1_800);

        Assert.Equal(0, a.ReversalPending);
        Assert.Empty(transaction.SettlementsAwaitingReversal);
    }

    [Fact]
    public void ApplyRefund_SameReferenceTwice_IsRecordedOnce()
    {
        var transaction = SettledCart();
        var plan = transaction.PlanRefund([ProductA2], null, null).Value!;

        transaction.ApplyRefund(plan, "re_1", RefundKind.Refund, "damaged", null);
        transaction.ApplyRefund(plan, "re_1", RefundKind.Refund, "damaged", null);

        Assert.Single(transaction.Refunds);
        Assert.Equal(2_000, transaction.AmountRefunded);
    }

    [Fact]
    public void FullRefund_MarksRefundedAndRaisesEvent_ThenNothingIsLeft()
    {
        var transaction = SettledCart();
        transaction.MarkSettlementTransferred(SellerA, "tr_a");
        transaction.MarkSettlementTransferred(SellerB, "tr_b");
        transaction.ClearDomainEvents();

        var plan = transaction.PlanRefund(null, null, null).Value!;
        transaction.ApplyRefund(plan, "re_full", RefundKind.Refund, "requested_by_customer", null);

        Assert.True(plan.IsFullRefund);
        Assert.True(transaction.Status.HasFlag(TransactionStatus.Refunded));
        Assert.Equal(5_400, transaction.SellerSettlements.Single(s => s.SellerId == SellerA).ReversalPending);
        Assert.Equal(3_600, transaction.SellerSettlements.Single(s => s.SellerId == SellerB).ReversalPending);
        Assert.All(transaction.SellerSettlements, s => Assert.Equal(SettlementStatus.Reversed, s.Status));
        Assert.Contains(transaction.DomainEvents, e => e is TransactionRefundedDomainEvent { IsFullRefund: true });
        Assert.Equal(TransactionErrors.AlreadyRefunded, transaction.PlanRefund(null, null, null).Error);
    }

    [Fact]
    public void FullRefundBeforeTransfer_LeavesNothingToTransfer()
    {
        var transaction = SettledCart();

        var plan = transaction.PlanRefund(null, null, null).Value!;
        transaction.ApplyRefund(plan, "re_full", RefundKind.Refund, "requested_by_customer", null);

        Assert.Empty(transaction.SettlementsAwaitingTransfer);
        Assert.All(transaction.SellerSettlements, s => Assert.Equal(SettlementStatus.Reversed, s.Status));
    }

    [Fact]
    public void LostDispute_TakesDisputedAmountBackFromSellers()
    {
        var transaction = SettledCart();
        transaction.MarkSettlementTransferred(SellerA, "tr_a");
        transaction.MarkSettlementTransferred(SellerB, "tr_b");

        transaction.OpenDispute("dp_1", 10_000);
        Assert.True(transaction.IsDisputed);

        var plan = transaction.CloseDispute("dp_1", won: false).Value!;
        transaction.ApplyRefund(plan, "dp_1", RefundKind.Chargeback, "dispute_lost", null);

        Assert.False(transaction.IsDisputed);
        Assert.Equal(10_000, transaction.AmountChargedBack);
        Assert.Equal(0, transaction.AmountRefunded);
        Assert.Equal(9_000, transaction.SettlementsAwaitingReversal.Sum(s => s.ReversalPending));
    }

    [Fact]
    public void WonDispute_ChangesNothingForSellers()
    {
        var transaction = SettledCart();
        transaction.OpenDispute("dp_1", 10_000);

        var result = transaction.CloseDispute("dp_1", won: true);

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value);
        Assert.False(transaction.IsDisputed);
        Assert.Equal(10_000, transaction.RefundableAmount);
    }

    [Fact]
    public void MarkFailed_OnUncapturedTransaction_Cancels()
    {
        var transaction = CartWithTwoSellers();

        transaction.MarkFailed("card_declined");

        Assert.True(transaction.Status.HasFlag(TransactionStatus.Cancelled));
        Assert.False(transaction.MarkCaptured(10_000).IsSuccess);
    }

    [Fact]
    public void SellerAccount_BecomesActiveOnlyWhenChargesAndPayoutsAreEnabled()
    {
        var account = SellerAccount.Create(SellerA, "acct_123", "us").Value!;
        Assert.Equal(SellerAccountStatus.Onboarding, account.Status);
        Assert.Equal("US", account.Country);
        Assert.False(account.CanReceiveFunds);

        account.UpdateCapabilities(chargesEnabled: false, payoutsEnabled: false, detailsSubmitted: true, "requirements.pending_verification");
        Assert.Equal(SellerAccountStatus.Restricted, account.Status);

        account.UpdateCapabilities(chargesEnabled: true, payoutsEnabled: true, detailsSubmitted: true, null);
        Assert.Equal(SellerAccountStatus.Active, account.Status);
        Assert.True(account.CanReceiveFunds);

        account.Deauthorize();
        account.UpdateCapabilities(true, true, true, null);
        Assert.Equal(SellerAccountStatus.Disabled, account.Status);
    }

    [Fact]
    public void SellerAccount_RequiresExternalAccountAndCountry()
    {
        Assert.False(SellerAccount.Create(SellerA, "", "US").IsSuccess);
        Assert.False(SellerAccount.Create(SellerA, "acct_1", "USA").IsSuccess);
    }

    // Seller A: 40.00 + 20.00, seller B: 40.00 → 100.00 total.
    private static Transaction CartWithTwoSellers() =>
        Cart((SellerA, ProductA1, 4_000), (SellerA, ProductA2, 2_000), (SellerB, ProductB1, 4_000));

    private static Transaction CapturedCart()
    {
        var transaction = CartWithTwoSellers();
        Assert.True(transaction.MarkCaptured(10_000).IsSuccess);
        return transaction;
    }

    private static Transaction SettledCart()
    {
        var transaction = CapturedCart();
        Assert.True(transaction.CreateSettlements(10m).IsSuccess);
        return transaction;
    }

    private static Transaction Cart(params (UserId Seller, ProductId Product, decimal Cents)[] items)
    {
        var transaction = Transaction.Create(
            new UserId(Guid.NewGuid()),
            nameof(TransactionStatus.Pending),
            new PaymentId(Guid.NewGuid()),
            Address(),
            new OrderId(Guid.NewGuid())).Value!;

        foreach (var (seller, product, cents) in items)
        {
            Assert.True(transaction.AddTransactionItem(seller, product, Money.Create("usd", cents)!, 1).IsSuccess);
        }

        return transaction;
    }

    private static Address Address() => new("1 Main", "Austin", "TX", "US", "78701");
}
