using ECommerceOS.Shared.Contracts.Messaging.Order;
using MassTransit;

namespace ECommerceOS.CatalogService.Infrastructure.Consumers;

/// <summary>Keeps stock and carts in step with how an order ended.</summary>
public class OrderOutcomeConsumer(IInventoryReservations reservations) :
    IConsumer<OrderConfirmed>,
    IConsumer<OrderCancelled>,
    IConsumer<OrderFailed>
{
    public Task Consume(ConsumeContext<OrderConfirmed> context) =>
        reservations.CompleteAsync(context.Message.OrderId, context.Message.CustomerId, context.CancellationToken);

    public Task Consume(ConsumeContext<OrderCancelled> context) =>
        reservations.ReleaseAsync(context.Message.OrderId, context.CancellationToken);

    public Task Consume(ConsumeContext<OrderFailed> context) =>
        context.Message.OrderId is { } orderId
            ? reservations.ReleaseAsync(orderId, context.CancellationToken)
            : Task.CompletedTask;
}
