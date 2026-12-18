using ECommerceOS.OrderService.Infrastructure.StateMachines;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using MassTransit;

namespace ECommerceOS.OrderService.Infrastructure.Consumers;

/// <summary>Announces a failed checkout through the outbox, so it reaches Kafka even if the service stops now.</summary>
public class ProcessRejectCheckoutConsumer(
    OrderDbContext dbContext,
    IAsyncSerializer<IIntegrationEvent> serializer) : IConsumer<RejectCheckout>
{
    private static readonly SerializationContext ValueContext = new(MessageComponentType.Value, "order");

    public async Task Consume(ConsumeContext<RejectCheckout> context)
    {
        // One failure per order: the saga sends this again when the answer got lost.
        var messageId = context.Message.OrderId.Value;
        if (await dbContext.OutBoxMessages.AnyAsync(m => m.MessageId == messageId, context.CancellationToken))
        {
            await Done(context);
            return;
        }

        var now = DateTime.UtcNow;
        var failed = new OrderFailed
        {
            OrderId = context.Message.OrderId,
            TransactionId = context.Message.TransactionId,
            CustomerId = context.Message.CustomerId,
            OrderItems = context.Message.OrderItems,
            Reason = context.Message.Reason,
            Version = 1,
            CreatedAt = now
        };

        dbContext.OutBoxMessages.Add(new OutboxMessage
        {
            MessageId = messageId,
            Type = nameof(OrderFailed),
            CreatedAt = now,
            IntegrationEvent = await serializer.SerializeAsync(failed, ValueContext)
        });
        await dbContext.SaveChangesAsync(context.CancellationToken);
        await Done(context);
    }

    private static Task Done(ConsumeContext<RejectCheckout> context) =>
        context.Publish(new CheckoutRejected { OrderId = context.Message.OrderId }, context.CancellationToken);
}
