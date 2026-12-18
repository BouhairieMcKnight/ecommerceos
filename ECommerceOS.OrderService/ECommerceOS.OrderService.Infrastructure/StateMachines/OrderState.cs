using ECommerceOS.Shared.DTOs;
using MassTransit;

namespace ECommerceOS.OrderService.Infrastructure.StateMachines;

/// <summary>Progress of one checkout, stored in <c>order_sagas</c>. Finished rows are kept, so a repeated event is recognised.</summary>
/// <remarks>
/// Must be a class: a record's hash code changes with its values, which breaks identity-based tracking of the instance.
/// </remarks>
public class OrderState : SagaStateMachineInstance
{
    /// <summary>The order id.</summary>
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = string.Empty;
    public OrderId OrderId => new(CorrelationId);
    public UserId CustomerId { get; set; } = new(Guid.Empty);
    public TransactionId TransactionId { get; set; } = new(Guid.Empty);
    public Address ShippingAddress { get; set; } = new("", "", "", "", "");
    public List<CheckoutDto> CheckoutDtos { get; set; } = [];

    /// <summary>The payment's outcome when it arrived before the order was created.</summary>
    public string Status { get; set; } = string.Empty;
    public string? FailureReason { get; set; }

    /// <summary>How often the current command was sent again.</summary>
    public int Attempts { get; set; }

    /// <summary>When to send the current command again; null when the saga is not waiting for an answer.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }
}
