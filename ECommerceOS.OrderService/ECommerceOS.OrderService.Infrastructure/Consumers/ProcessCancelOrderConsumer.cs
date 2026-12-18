using ECommerceOS.OrderService.Application.Orders.Command.CancelOrder;
using ECommerceOS.OrderService.Infrastructure.StateMachines;
using MassTransit;
using MediatR;

namespace ECommerceOS.OrderService.Infrastructure.Consumers;

public class ProcessCancelOrderConsumer(
    IMediator mediator,
    ILogger<ProcessCancelOrderConsumer> logger) : IConsumer<CancelOrder>
{
    public async Task Consume(ConsumeContext<CancelOrder> context)
    {
        var command = new CancelOrderCommand(context.Message.OrderId, context.Message.CustomerId);
        var result = await mediator.Send(command, context.CancellationToken);

        if (!result.IsSuccess)
        {
            // No answer: the saga keeps waiting and sends the command again later.
            logger.LogError("Order {OrderId} could not be cancelled: {Reason}",
                context.Message.OrderId, result.Error?.Description);
            return;
        }

        await context.Publish(
            new OrderCancellationCompleted { OrderId = context.Message.OrderId }, context.CancellationToken);
    }
}
