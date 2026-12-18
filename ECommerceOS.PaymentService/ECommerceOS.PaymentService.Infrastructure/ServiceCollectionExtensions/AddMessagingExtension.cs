using ECommerceOS.Shared.Resilience;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.PaymentService.Infrastructure.Consumers;
using ECommerceOS.PaymentService.Infrastructure.Messaging.Middleware;
using ECommerceOS.PaymentService.Infrastructure.StateMachines;
using ECommerceOS.Shared.Contracts.Messaging.Catalog;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using MassTransit;

namespace ECommerceOS.PaymentService.Infrastructure.ServiceCollectionExtensions;

public static class AddMessagingExtension
{
    public static void AddMessaging(this IServiceCollection services)
    {
        services.ReleaseWaitingMessagesOnStop();
        services.AddMassTransit(options =>
        {
            options.AddCheckoutHandling();

            options.UsingInMemory((context, cfg) =>
            {
                cfg.UseCheckoutBus(context);
            });

            options.AddRider(rider =>
            {
                rider.AddSagaStateMachine<CheckoutStateMachine, CheckoutState>().EntityFrameworkRepository(StoreInPaymentDatabase);

                rider.UsingKafka((context, cfg) =>
                {
                    cfg.Host(context);
                    cfg.Acks = Acks.All;
                    cfg.ClientId = "payment-service";
                    // Fixed group: checkouts are stored, so a restart continues where it stopped instead of replaying every event.
                    const string groupId = "payment-service";
                    
                    cfg.TopicEndpoint<string, OrderEvent>("order-event", groupId, endpoint =>
                    {
                        endpoint.UseKafkaConsumerRetry(context);
                        endpoint.UseInMemoryOutbox(context);
                        endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                        
                        var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
                        endpoint.SetValueDeserializer(new AvroDeserializer<OrderEvent>(schemaRegistryClient)
                            .AsSyncOverAsync());
                        
                        endpoint.UseAvroUnionMessageTypeFilter<OrderEvent>(m => m.IntegrationEvent!);
                        
                        endpoint.ConfigureSaga<CheckoutState>(context);
                    });

                    cfg.TopicEndpoint<string, CatalogEvent>("catalog-event", groupId, endpoint =>
                    {
                        endpoint.UseKafkaConsumerRetry(context);
                        endpoint.UseInMemoryOutbox(context);
                        endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                        
                        var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
                        endpoint.SetValueDeserializer(new AvroDeserializer<CatalogEvent>(schemaRegistryClient)
                            .AsSyncOverAsync());
                        
                        endpoint.UseAvroUnionMessageTypeFilter<CatalogEvent>(m => m.IntegrationEvent!);
                        
                        endpoint.ConfigureSaga<CheckoutState>(context);
                    });
                });
            });
        });
    }

    /// <summary>The checkout saga and the consumers it sends commands to, on the in-process bus.</summary>
    public static void AddCheckoutHandling(this IBusRegistrationConfigurator options)
    {
        options.AddConsumer<ProcessCapturePaymentConsumer>();
        options.AddConsumer<ProcessCancelTransactionConsumer>();
        options.AddSagaStateMachine<CheckoutStateMachine, CheckoutState>().EntityFrameworkRepository(StoreInPaymentDatabase);
    }

    /// <summary>
    /// One row per checkout, locked while an event is handled, so events for the same checkout wait for each other.
    /// </summary>
    private static void StoreInPaymentDatabase(IEntityFrameworkSagaRepositoryConfigurator<CheckoutState> repository)
    {
        repository.ConcurrencyMode = ConcurrencyMode.Pessimistic;
        repository.IsolationLevel = System.Data.IsolationLevel.ReadCommitted;
        repository.ExistingDbContext<PaymentDbContext>();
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
