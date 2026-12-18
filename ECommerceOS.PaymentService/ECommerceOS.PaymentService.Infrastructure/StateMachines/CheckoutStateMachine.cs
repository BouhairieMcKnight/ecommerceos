using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using MassTransit;

namespace ECommerceOS.PaymentService.Infrastructure.StateMachines;

/// <summary>
/// Captures the buyer's authorization once both the order is placed and Stripe reports the funds as capturable
/// (in either order), and gives the money back when the order fails or is cancelled at any point.
/// <para>
/// A state that waits for a consumer's answer sends its command again when the answer is overdue
/// (<see cref="ResumePaymentCheckout"/>), so every command must be safe to repeat.
/// </para>
/// </summary>
public class CheckoutStateMachine : MassTransitStateMachine<CheckoutState>
{
    public CheckoutStateMachine()
    {
        Event(() => PaymentIntentCompleted, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => PaymentIntentCapturable, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => OrderSubmitted, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => OrderCancelled, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => OrderFailed, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => TransactionFailed, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => CancelSucceeded, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => CancelFailed, x => x.CorrelateById(context => context.Message.TransactionId.Value));
        Event(() => Resume, x => x.CorrelateById(context => context.Message.CorrelationId));

        InstanceState(x => x.CurrentState);

        // Events can be delivered twice, and an answer can arrive after its command was sent again.
        OnUnhandledEvent(context =>
        {
            LogContext.Info?.Log("Payment {TransactionId} ignored {Event} in state {State}",
                context.Saga.CorrelationId, context.Event.Name, context.Saga.CurrentState);
            return Task.CompletedTask;
        });

        Initially(
            When(OrderSubmitted)
                .Then(RecordOrder)
                .TransitionTo(ProcessingOrder),
            Acknowledge(When(PaymentIntentCapturable))
                .Then(RecordAuthorization)
                .TransitionTo(ProcessingOrder));

        // Waits for Kafka and Stripe, which both keep their messages, so there is nothing to send again.
        During(ProcessingOrder,
            CaptureWhenReady(When(OrderSubmitted).Then(RecordOrder)),
            CaptureWhenReady(Acknowledge(When(PaymentIntentCapturable)).Then(RecordAuthorization)),
            // The transaction could not be created; its authorization is already released.
            When(TransactionFailed).TransitionTo(Closed));

        During(CapturingPayment,
            When(PaymentIntentCompleted).TransitionTo(Captured),
            CancelPayment(When(TransactionFailed), context => context.Message.Reason),
            Retry(When(Resume)).Publish(context => Capture(context.Saga)));

        // Stripe redelivers until it is answered, so answer in every state.
        During([CapturingPayment, Captured, CancellingPayment, Closed],
            Acknowledge(When(PaymentIntentCapturable)));

        // Initial included: an order can fail before Stripe reports its payment as capturable.
        // CancelTransaction voids an uncaptured payment and refunds a captured one.
        During([Initial, ProcessingOrder, CapturingPayment, Captured],
            CancelPayment(
                When(OrderFailed).Then(context => context.Saga.CustomerId = context.Message.CustomerId),
                context => context.Message.Reason),
            CancelPayment(
                When(OrderCancelled).Then(context => context.Saga.CustomerId = context.Message.CustomerId),
                context => context.Message.Reason));

        During(CancellingPayment,
            When(CancelSucceeded).TransitionTo(Closed),
            // The consumer logged why. The money is still owed, so stay here and try again later.
            Ignore(CancelFailed),
            Retry(When(Resume)).Publish(context => Cancel(context.Saga)));

        foreach (var waiting in new[] { CapturingPayment, CancellingPayment })
        {
            WhenEnter(waiting, enter => enter.Then(context =>
            {
                context.Saga.Attempts = 0;
                context.Saga.NextAttemptAt = SagaRetryPolicy.NextAttemptAt(DateTimeOffset.UtcNow, 0);
            }));
        }

        foreach (var idle in new[] { Captured, Closed })
        {
            WhenEnter(idle, enter => enter.Then(context => context.Saga.NextAttemptAt = null));
        }
    }

    private static EventActivityBinder<CheckoutState, PaymentIntentCapturable> Acknowledge(
        EventActivityBinder<CheckoutState, PaymentIntentCapturable> binder) =>
        binder.Respond(context => new PaymentAuthorizationRecorded { TransactionId = context.Message.TransactionId });

    private EventActivityBinder<CheckoutState, T> CaptureWhenReady<T>(EventActivityBinder<CheckoutState, T> binder)
        where T : class =>
        binder.If(context => context.Saga.OrderReceived && context.Saga.PaymentAuthorized, ready => ready
            .IfElse(context => context.Saga.ValidateCapturable,
                capture => capture
                    .Publish(context => Capture(context.Saga))
                    .TransitionTo(CapturingPayment),
                insufficient => CancelPayment(insufficient, _ => "Insufficient Funds")));

    private EventActivityBinder<CheckoutState, T> CancelPayment<T>(
        EventActivityBinder<CheckoutState, T> binder, Func<BehaviorContext<CheckoutState, T>, string?> reason)
        where T : class =>
        binder
            .Then(context => context.Saga.CancelReason = reason(context))
            .Publish(context => Cancel(context.Saga))
            .TransitionTo(CancellingPayment);

    private static EventActivityBinder<CheckoutState, ResumePaymentCheckout> Retry(
        EventActivityBinder<CheckoutState, ResumePaymentCheckout> binder) =>
        binder.Then(context =>
        {
            var saga = context.Saga;
            saga.NextAttemptAt = SagaRetryPolicy.NextAttemptAt(DateTimeOffset.UtcNow, ++saga.Attempts);
            if (saga.NextAttemptAt is null)
            {
                LogContext.Error?.Log("Payment {TransactionId} is stuck in {State} after {Attempts} attempts and needs manual handling",
                    saga.CorrelationId, saga.CurrentState, saga.Attempts);
            }
        });

    private static void RecordOrder(BehaviorContext<CheckoutState, OrderSubmitted> context)
    {
        context.Saga.CustomerId = context.Message.CustomerId;
        context.Saga.OrderId = context.Message.OrderId;
        context.Saga.TotalAmount = context.Message.OrderItems.Sum(item => (long)item.Cost.Amount);
        context.Saga.OrderReceived = true;
    }

    private static void RecordAuthorization(BehaviorContext<CheckoutState, PaymentIntentCapturable> context)
    {
        context.Saga.CapturableAmount = context.Message.CapturableAmount;
        context.Saga.Currency = context.Message.Currency;
        context.Saga.PaymentAuthorized = true;
    }

    private static CapturePayment Capture(CheckoutState saga) => new()
    {
        // Stable across redeliveries, so Stripe never captures twice.
        IdempotencyKey = saga.CorrelationId,
        TransactionId = saga.TransactionId,
        OrderId = saga.OrderId,
        CustomerId = saga.CustomerId,
        Amount = saga.TotalAmount,
        Currency = saga.Currency
    };

    private static CancelTransaction Cancel(CheckoutState saga) => new()
    {
        TransactionId = saga.TransactionId,
        CustomerId = saga.CustomerId,
        Reason = saga.CancelReason ?? "Cancelled"
    };

    public State ProcessingOrder { get; private set; } = null!;
    public State CapturingPayment { get; private set; } = null!;

    /// <summary>The buyer has paid. The order can still be cancelled, which refunds them.</summary>
    public State Captured { get; private set; } = null!;
    public State CancellingPayment { get; private set; } = null!;

    /// <summary>The buyer's money was released or refunded.</summary>
    public State Closed { get; private set; } = null!;

    public Event<PaymentIntentCompleted> PaymentIntentCompleted { get; private set; } = null!;
    public Event<PaymentIntentCapturable> PaymentIntentCapturable { get; private set; } = null!;
    public Event<OrderSubmitted> OrderSubmitted { get; private set; } = null!;
    public Event<OrderCancelled> OrderCancelled { get; private set; } = null!;
    public Event<OrderFailed> OrderFailed { get; private set; } = null!;
    public Event<TransactionFailed> TransactionFailed { get; private set; } = null!;
    public Event<TransactionSuccessfullyCancelled> CancelSucceeded { get; private set; } = null!;
    public Event<TransactionFailedCancel> CancelFailed { get; private set; } = null!;
    public Event<ResumePaymentCheckout> Resume { get; private set; } = null!;
}
