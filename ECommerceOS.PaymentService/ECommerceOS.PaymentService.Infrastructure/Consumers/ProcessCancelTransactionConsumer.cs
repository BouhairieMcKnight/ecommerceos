using ECommerceOS.PaymentService.Application.Transactions.Command.CancelTransaction;
using ECommerceOS.PaymentService.Infrastructure.StateMachines;
using MassTransit;

namespace ECommerceOS.PaymentService.Infrastructure.Consumers;

public class ProcessCancelTransactionConsumer(
    IMediator mediator,
    ILogger<ProcessCancelTransactionConsumer> logger) : IConsumer<CancelTransaction>
{
    public async Task Consume(ConsumeContext<CancelTransaction> context)
    {
        var command = new CancelTransactionCommand
        {
            TransactionId = context.Message.TransactionId,
            CustomerId = context.Message.CustomerId,
            Reason = context.Message.Reason
        };

        var result = await mediator.Send(command, context.CancellationToken);

        if (result.IsSuccess)
        {
            await context.Publish<TransactionSuccessfullyCancelled>(new TransactionSuccessfullyCancelled
            {
                TransactionId = context.Message.TransactionId,
                Status = result.Value!
            });
            return;
        }
            
        // The buyer may still be charged for an order that no longer exists, so this needs a person to look at it.
        logger.LogError(
            "Cancelling the payment of transaction {TransactionId} did not complete: {Reason}",
            context.Message.TransactionId, result.Error!.Description);

        await context.Publish<TransactionFailedCancel>(new TransactionFailedCancel
        {
            TransactionId = context.Message.TransactionId,
            Error = result.Error!.Description
        });
    }
}