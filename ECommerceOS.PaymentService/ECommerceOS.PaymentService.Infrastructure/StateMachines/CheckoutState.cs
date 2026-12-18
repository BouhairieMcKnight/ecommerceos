using MassTransit;

namespace ECommerceOS.PaymentService.Infrastructure.StateMachines;

/// <summary>Progress of one payment, stored in <c>checkout_sagas</c>. Finished rows are kept, so a repeated event is recognised.</summary>
/// <remarks>
/// Must be a class: a record's hash code changes with its values, which breaks identity-based tracking of the instance.
/// </remarks>
public class CheckoutState : SagaStateMachineInstance
{
    /// <summary>The transaction id.</summary>
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = string.Empty;
    public TransactionId TransactionId => new(CorrelationId);
    public OrderId OrderId { get; set; } = new(Guid.Empty);
    public UserId CustomerId { get; set; } = new(Guid.Empty);
    public long TotalAmount { get; set; }
    public long CapturableAmount { get; set; }
    public string Currency { get; set; } = "usd";
    public bool OrderReceived { get; set; }
    public bool PaymentAuthorized { get; set; }
    public string? CancelReason { get; set; }

    /// <summary>How often the current command was sent again.</summary>
    public int Attempts { get; set; }

    /// <summary>When to send the current command again; null when the saga is not waiting for an answer.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    public bool ValidateCapturable => CapturableAmount >= TotalAmount;
}
