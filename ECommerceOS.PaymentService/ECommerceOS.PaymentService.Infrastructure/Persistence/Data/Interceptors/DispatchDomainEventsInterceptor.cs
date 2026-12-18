// -----------------------------------------------------------------------------
// This file was adapted from 'How To Use EF Core Interceptors',
// part of Milan Jovanović's Blog.
//
//   Author:  Milan Jovanović, aka "m-jovanovic",
//   Source:  https://milanjovanovic.tech/blog/how-to-use-ef-core-interceptors
//
// -----------------------------------------------------------------------------

using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using ECommerceOS.Shared.DTOs;
using MassTransit;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Interceptors;

public class DispatchDomainEventsInterceptor(
    TimeProvider timeProvider,
    IAsyncSerializer<IIntegrationEvent> serializer,
    IPublishEndpoint publisher) : SaveChangesInterceptor
{
    private static readonly SerializationContext ValueContext = new(MessageComponentType.Value, "identity");

    // public override InterceptionResult<int> SavingChanges(DbContextEventData eventData,
    //     InterceptionResult<int> result)
    // {
    //     var dbContext = eventData.Context;
    //     ConvertToOutbox(dbContext);
    //
    //     return base.SavingChanges(eventData, result);
    // }
    
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = new())
    {
        var dbContext = eventData.Context;
        await ConvertToOutbox(dbContext);
        
        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private async Task ConvertToOutbox(DbContext?  dbContext) 
    {
        if (dbContext == null)
        {
            return;
        }

        var outBoxMessages = dbContext.ChangeTracker
            .Entries<IAggregateRoot>()
            .Select(entry => entry.Entity)
            .SelectMany(aggregate =>
            {
                List<IDomainEvent> domainEvents = aggregate.DomainEvents.ToList();
                aggregate.ClearDomainEvents();
                return domainEvents;
            })
            .Select(domainEvent =>
            {
                IIntegrationEvent? integrationEvent = domainEvent switch
                {
                    TransactionCreatedDomainEvent @event => new TransactionSubmitted
                    {
                        OrderId = @event.OrderId,
                        CustomerId = @event.CustomerId,
                        TransactionItems = ToCheckoutItems(@event.TransactionItems),
                        TransactionId = @event.TransactionId,
                        CreatedAt = @event.OccurredOn.DateTime,
                        Address = @event.Address
                    },
                    TransactionConfirmedDomainEvent @event => new TransactionConfirmed
                    {
                        OrderId = @event.OrderId,
                        TransactionId = @event.TransactionId,
                        CreatedAt = @event.OccurredOn.DateTime, 
                        Total = @event.Total,
                        CustomerId = @event.CustomerId,
                    },
                    // Lets the order saga cancel the order when the payment is voided or declined.
                    TransactionCancelledDomainEvent @event => new TransactionCancelled
                    {
                        TransactionId = @event.TransactionId,
                        CustomerId = @event.CustomerId,
                        OrderId = @event.OrderId,
                        Reason = @event.Reason,
                        Version = 1,
                        CreatedAt = @event.OccurredOn.UtcDateTime
                    },
                    TransactionRefundedDomainEvent @event => new TransactionRefunded
                    {
                        TransactionId = @event.TransactionId,
                        CustomerId = @event.CustomerId,
                        OrderId = @event.OrderId,
                        Address = @event.Address,
                        TransactionItems = ToCheckoutItems(@event.RefundedProducts),
                        Version = 1,
                        CreatedAt = @event.OccurredOn.UtcDateTime
                    },
                    _ => null
                };

                publisher.Publish(domainEvent);
                
                return integrationEvent;
            }).Where(integrationEvent => integrationEvent is not null)
            .Select(async integrationEvent => new OutboxMessage
            {
                MessageId = Guid.NewGuid(),
                Type = integrationEvent!.GetType().Name,
                CreatedAt = timeProvider.GetUtcNow().DateTime,
                IntegrationEvent = await serializer.SerializeAsync(integrationEvent, ValueContext)
            }).ToList();
        
        var messages = await Task.WhenAll(outBoxMessages);
        
        await dbContext.Set<OutboxMessage>().AddRangeAsync(messages);
    }

    // Mapped by hand: the price is called Amount here and Cost in the contract, so a by-name mapper drops it.
    private static List<CheckoutDto> ToCheckoutItems(IEnumerable<TransactionItem> items) =>
        items.Select(item => new CheckoutDto
        {
            ProductId = item.ProductId,
            SellerId = item.SellerId,
            Cost = item.Amount,
            Quantity = item.Quantity
        }).ToList();
}
