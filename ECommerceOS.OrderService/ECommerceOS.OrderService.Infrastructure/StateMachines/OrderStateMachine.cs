using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using MassTransit;

namespace ECommerceOS.OrderService.Infrastructure.StateMachines;

/// <summary>
/// Turns a paid-for checkout into an order: reserve stock, create the order, then confirm or cancel it
/// depending on how the payment ends. Before the order exists, any failure rejects the checkout, which
/// releases the stock and the buyer's money.
/// <para>
/// A state that waits for a consumer's answer sends its command again when the answer is overdue
/// (<see cref="ResumeOrderCheckout"/>), so every command must be safe to repeat.
/// </para>
/// </summary>
public class OrderStateMachine : MassTransitStateMachine<OrderState>
{
    public OrderStateMachine()
    {
        Event(() => TransactionSubmitted, x =>
        {
            x.CorrelateById(context => context.Message.OrderId!.Value);
            x.SelectId(context => context.Message.OrderId!.Value);
        });
        Event(() => TransactionConfirmed, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => TransactionCancelled, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => ReserveSucceeded, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => ReserveFailed, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => ReserveFaulted, x => x.CorrelateById(context => context.Message.Message.OrderId.Value));
        Event(() => SubmitOrderSucceeded, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => SubmitOrderFailed, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => SubmitOrderFaulted, x => x.CorrelateById(context => context.Message.Message.OrderId.Value));
        Event(() => ConfirmOrderSucceeded, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => ConfirmOrderFailed, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => CheckoutRejected, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => OrderCancellationCompleted, x => x.CorrelateById(context => context.Message.OrderId.Value));
        Event(() => Resume, x => x.CorrelateById(context => context.Message.CorrelationId));

        InstanceState(x => x.CurrentState);

        // Events can be delivered twice, and an answer can arrive after its command was sent again.
        OnUnhandledEvent(context =>
        {
            LogContext.Info?.Log("Checkout {OrderId} ignored {Event} in state {State}",
                context.Saga.CorrelationId, context.Event.Name, context.Saga.CurrentState);
            return Task.CompletedTask;
        });

        Initially(
            When(TransactionSubmitted)
                .Then(context =>
                {
                    context.Saga.TransactionId = context.Message.TransactionId!;
                    context.Saga.CustomerId = context.Message.CustomerId!;
                    context.Saga.CheckoutDtos = context.Message.TransactionItems;
                    context.Saga.ShippingAddress = context.Message.Address;
                })
                .Publish(context => Reserve(context.Saga))
                .TransitionTo(ReservingInventory)
        );

        During(ReservingInventory,
            When(ReserveSucceeded)
                .Publish(context => Submit(context.Saga))
                .TransitionTo(SubmittingOrder),
            RejectCheckout(When(ReserveFailed), context => context.Message.Reason ?? "Inventory could not be reserved"),
            RejectCheckout(When(ReserveFaulted), _ => "Inventory could not be reserved"),
            Retry(When(Resume)).Publish(context => Reserve(context.Saga)));

        // The payment's outcome can arrive before the order exists. Remember it until then.
        During([ReservingInventory, SubmittingOrder],
            When(TransactionConfirmed).Then(context => context.Saga.Status = nameof(TransactionConfirmed)),
            When(TransactionCancelled).Then(context => context.Saga.Status = nameof(TransactionCancelled)));

        During(SubmittingOrder,
            When(SubmitOrderSucceeded)
                .IfElse(context => context.Saga.Status == nameof(TransactionConfirmed),
                    confirmed => confirmed.Publish(context => Confirm(context.Saga)).TransitionTo(ConfirmingOrder),
                    other => other.IfElse(context => context.Saga.Status == nameof(TransactionCancelled),
                        cancelled => CancelOrder(cancelled, nameof(TransactionCancelled)),
                        waiting => waiting.TransitionTo(ProcessingTransaction))),
            RejectCheckout(When(SubmitOrderFailed), context => context.Message.Reason ?? "The order could not be created"),
            RejectCheckout(When(SubmitOrderFaulted), _ => "The order could not be created"),
            Retry(When(Resume)).Publish(context => Submit(context.Saga)));

        // Waits for Kafka, which keeps its messages, so there is nothing to send again.
        During(ProcessingTransaction,
            When(TransactionConfirmed)
                .Publish(context => Confirm(context.Saga))
                .TransitionTo(ConfirmingOrder),
            CancelOrder(When(TransactionCancelled), nameof(TransactionCancelled)));

        During(ConfirmingOrder,
            When(ConfirmOrderSucceeded).TransitionTo(Completed),
            CancelOrder(When(ConfirmOrderFailed), nameof(ConfirmOrderFailed)),
            Retry(When(Resume)).Publish(context => Confirm(context.Saga)));

        During(RejectingCheckout,
            When(CheckoutRejected).TransitionTo(Closed),
            Retry(When(Resume)).Publish(context => Reject(context.Saga)));

        During(CancellingOrder,
            When(OrderCancellationCompleted).TransitionTo(Closed),
            Retry(When(Resume)).Publish(context => Cancel(context.Saga)));

        foreach (var waiting in new[] { ReservingInventory, SubmittingOrder, ConfirmingOrder, RejectingCheckout, CancellingOrder })
        {
            WhenEnter(waiting, enter => enter.Then(context =>
            {
                context.Saga.Attempts = 0;
                context.Saga.NextAttemptAt = SagaRetryPolicy.NextAttemptAt(DateTimeOffset.UtcNow, 0);
            }));
        }

        foreach (var idle in new[] { ProcessingTransaction, Completed, Closed })
        {
            WhenEnter(idle, enter => enter.Then(context => context.Saga.NextAttemptAt = null));
        }
    }

    private EventActivityBinder<OrderState, T> RejectCheckout<T>(
        EventActivityBinder<OrderState, T> binder, Func<BehaviorContext<OrderState, T>, string> reason) where T : class =>
        binder
            .Then(context => context.Saga.FailureReason = reason(context))
            .Publish(context => Reject(context.Saga))
            .TransitionTo(RejectingCheckout);

    private EventActivityBinder<OrderState, T> CancelOrder<T>(
        EventActivityBinder<OrderState, T> binder, string reason) where T : class =>
        binder
            .Then(context => context.Saga.FailureReason = reason)
            .Publish(context => Cancel(context.Saga))
            .TransitionTo(CancellingOrder);

    private static EventActivityBinder<OrderState, ResumeOrderCheckout> Retry(
        EventActivityBinder<OrderState, ResumeOrderCheckout> binder) =>
        binder.Then(context =>
        {
            var saga = context.Saga;
            saga.NextAttemptAt = SagaRetryPolicy.NextAttemptAt(DateTimeOffset.UtcNow, ++saga.Attempts);
            if (saga.NextAttemptAt is null)
            {
                LogContext.Error?.Log("Checkout {OrderId} is stuck in {State} after {Attempts} attempts and needs manual handling",
                    saga.CorrelationId, saga.CurrentState, saga.Attempts);
            }
        });

    private static ReserveInventory Reserve(OrderState saga) => new()
    {
        OrderId = saga.OrderId,
        CustomerId = saga.CustomerId,
        ReserveProducts = saga.CheckoutDtos.Select(item => new ReserveProduct
        {
            ProductId = item.ProductId,
            Quantity = item.Quantity
        }).ToList()
    };

    private static SubmitOrder Submit(OrderState saga) => new()
    {
        OrderId = saga.OrderId,
        CustomerId = saga.CustomerId,
        OrderItems = saga.CheckoutDtos,
        TransactionId = saga.TransactionId,
        ShippingAddress = saga.ShippingAddress
    };

    private static RejectCheckout Reject(OrderState saga) => new()
    {
        OrderId = saga.OrderId,
        TransactionId = saga.TransactionId,
        CustomerId = saga.CustomerId,
        OrderItems = saga.CheckoutDtos,
        Reason = saga.FailureReason ?? "The checkout failed"
    };

    private static ConfirmOrder Confirm(OrderState saga) => new()
    {
        OrderId = saga.OrderId,
        ExpectedDeliveryDate = DateTimeOffset.UtcNow.AddDays(3)
    };

    private static CancelOrder Cancel(OrderState saga) => new()
    {
        OrderId = saga.OrderId,
        CustomerId = saga.CustomerId,
        Reason = saga.FailureReason
    };

    public State ReservingInventory { get; private set; } = null!;
    public State SubmittingOrder { get; private set; } = null!;
    public State ProcessingTransaction { get; private set; } = null!;
    public State ConfirmingOrder { get; private set; } = null!;
    public State RejectingCheckout { get; private set; } = null!;
    public State CancellingOrder { get; private set; } = null!;

    /// <summary>The order is paid and confirmed.</summary>
    public State Completed { get; private set; } = null!;

    /// <summary>The checkout was rejected or its order cancelled.</summary>
    public State Closed { get; private set; } = null!;

    public Event<TransactionSubmitted> TransactionSubmitted { get; private set; } = null!;
    public Event<TransactionConfirmed> TransactionConfirmed { get; private set; } = null!;
    public Event<TransactionCancelled> TransactionCancelled { get; private set; } = null!;
    public Event<ReserveSucceeded> ReserveSucceeded { get; private set; } = null!;
    public Event<ReserveFailed> ReserveFailed { get; private set; } = null!;
    public Event<Fault<ReserveInventory>> ReserveFaulted { get; private set; } = null!;
    public Event<SubmitOrderSucceeded> SubmitOrderSucceeded { get; private set; } = null!;
    public Event<SubmitOrderFailed> SubmitOrderFailed { get; private set; } = null!;
    public Event<Fault<SubmitOrder>> SubmitOrderFaulted { get; private set; } = null!;
    public Event<ConfirmOrderSucceeded> ConfirmOrderSucceeded { get; private set; } = null!;
    public Event<ConfirmOrderFailed> ConfirmOrderFailed { get; private set; } = null!;
    public Event<CheckoutRejected> CheckoutRejected { get; private set; } = null!;
    public Event<OrderCancellationCompleted> OrderCancellationCompleted { get; private set; } = null!;
    public Event<ResumeOrderCheckout> Resume { get; private set; } = null!;
}
