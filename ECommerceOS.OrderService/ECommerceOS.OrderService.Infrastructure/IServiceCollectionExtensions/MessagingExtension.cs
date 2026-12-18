using ECommerceOS.Shared.Resilience;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.OrderService.Infrastructure.Consumers;
using ECommerceOS.OrderService.Infrastructure.Middleware;
using ECommerceOS.OrderService.Infrastructure.StateMachines;
using ECommerceOS.Shared.Contracts.Messaging.Catalog;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using ECommerceOS.OrderService.Infrastructure.Persistence;
using MassTransit;

namespace ECommerceOS.OrderService.Infrastructure.IServiceCollectionExtensions;

public static class MessagingExtension
{
    public static void AddMessagingServices(this IServiceCollection services)
    {
        services.ReleaseWaitingMessagesOnStop();
        services.AddMassTransit(options =>
        {
            options.SetKebabCaseEndpointNameFormatter();
            options.AddCheckoutHandling();

            options.UsingInMemory((context, cfg) =>
            {
                cfg.UseCheckoutBus(context);
            });
            
            options.AddRider(rider =>
            {
                rider.AddSagaStateMachine<OrderStateMachine, OrderState>().EntityFrameworkRepository(StoreInOrderDatabase);
                
                rider.UsingKafka((context, cfg) =>
                {
                    cfg.Host(context);
                    cfg.Acks = Acks.All;
                    cfg.ClientId = "order-service";
                    // Fixed group: checkouts are stored, so a restart continues where it stopped instead of replaying every event.
                    const string groupId = "order-service";
                    cfg.TopicEndpoint<string, PaymentEvent>("payment-event", groupId, endpoint =>
                    {
                        endpoint.UseKafkaConsumerRetry(context);
                        endpoint.UseInMemoryOutbox(context);
                        endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                        
                        var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
                        endpoint.SetValueDeserializer(new AvroDeserializer<PaymentEvent>(schemaRegistryClient)
                            .AsSyncOverAsync());
                        
                        endpoint.UseAvroUnionMessageTypeFilter<PaymentEvent>(m => m.IntegrationEvent);
                        endpoint.ConfigureSaga<OrderState>(context);
                    });

                    cfg.TopicEndpoint<string, CatalogEvent>("catalog-event", groupId, endpoint =>
                    {
                        endpoint.UseKafkaConsumerRetry(context);
                        endpoint.UseInMemoryOutbox(context);
                        endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                        
                        var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
                        endpoint.SetValueDeserializer(new AvroDeserializer<CatalogEvent>(schemaRegistryClient)
                            .AsSyncOverAsync());
                        
                        endpoint.UseAvroUnionMessageTypeFilter<CatalogEvent>(m => m.IntegrationEvent);
                        endpoint.ConfigureSaga<OrderState>(context);
                    });
                });
            });
        });
    }

    /// <summary>
    /// The saga and the consumers it talks to. The saga is registered on this bus as well as on the Kafka rider:
    /// Kafka starts it, and the consumers' replies are published here.
    /// </summary>
    public static void AddCheckoutHandling(this IBusRegistrationConfigurator options)
    {
        options.AddSagaStateMachine<OrderStateMachine, OrderState>().EntityFrameworkRepository(StoreInOrderDatabase);
        options.AddConsumer<ProcessInventoryReservationConsumer>();
        options.AddConsumer<ProcessSubmitOrderConsumer>();
        options.AddConsumer<ProcessConfirmOrderConsumer>();
        options.AddConsumer<ProcessCancelOrderConsumer>();
        options.AddConsumer<ProcessRejectCheckoutConsumer>();
    }

    /// <summary>
    /// One row per checkout, locked while an event is handled, so events for the same checkout wait for each other.
    /// </summary>
    private static void StoreInOrderDatabase(IEntityFrameworkSagaRepositoryConfigurator<OrderState> repository)
    {
        repository.ConcurrencyMode = ConcurrencyMode.Pessimistic;
        repository.IsolationLevel = System.Data.IsolationLevel.ReadCommitted;
        repository.ExistingDbContext<OrderDbContext>();
        repository.UsePostgres();
    }

    /// <summary>
    /// Publishes what a saga or consumer sends only after it finished, so after its changes are saved.
    /// Otherwise an answer could arrive before the state that waits for it exists.
    /// </summary>
    public static void UseCheckoutBus(this IInMemoryBusFactoryConfigurator cfg, IBusRegistrationContext context)
    {
        cfg.UseConsumerRetry(context);
        cfg.UseInMemoryOutbox(context);
        cfg.ConfigureEndpoints(context);
    }

    private static void Host(this IKafkaFactoryConfigurator configurator, IRiderRegistrationContext context)
    {
        var configuration = context.GetRequiredService<IConfiguration>();
        var connectionString = configuration.GetConnectionString("kafka");
        configurator.Host(connectionString);
    }
}
