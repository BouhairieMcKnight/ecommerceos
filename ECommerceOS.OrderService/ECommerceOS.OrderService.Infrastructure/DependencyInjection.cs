using ECommerceOS.Shared.Resilience;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.OrderService.Infrastructure.Background;
using ECommerceOS.OrderService.Infrastructure.Caching;
using ECommerceOS.OrderService.Infrastructure.Grpc;
using ECommerceOS.OrderService.Infrastructure.Idempotency;
using ECommerceOS.OrderService.Infrastructure.IServiceCollectionExtensions;
using ECommerceOS.ReservationService;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using Microsoft.AspNetCore.Builder;
using Quartz;

namespace ECommerceOS.OrderService.Infrastructure;

public static class DependencyInjection
{
    public static void AddInfrastructure(this WebApplicationBuilder builder)
    {
        builder.Services.AddAvroRegistrationExtension();
        builder.AddKafkaProducer<string, OrderEvent>("kafka", (sp, config) =>
        {
            var serializerConfig = new AvroSerializerConfig
            {
                AutoRegisterSchemas = true,
                SubjectNameStrategy = SubjectNameStrategy.Record
            };
            
            var schemaRegistryClient = sp.GetRequiredService<ISchemaRegistryClient>();
            config.SetValueSerializer(new AvroSerializer<OrderEvent>(schemaRegistryClient, serializerConfig));
        });
        
        // Before messaging: hosted services start in this order, and checkouts are read from the database.
        builder.AddPersistence();

        builder.Services.AddMessagingServices();
        
        builder.Services.AddQuartz(configure =>
        {
            var jobKey = new JobKey(nameof(OutBoxPublisher));

            configure
                .AddJob<OutBoxPublisher>(jobKey)
                .AddTrigger(trigger =>
                    trigger.ForJob(jobKey)
                        .WithSimpleSchedule(schedule =>
                            schedule.WithIntervalInSeconds(10)
                                .RepeatForever()));

            var recoveryJobKey = new JobKey(nameof(CheckoutRecoveryJob));
            configure
                .AddJob<CheckoutRecoveryJob>(recoveryJobKey)
                .AddTrigger(trigger =>
                    trigger.ForJob(recoveryJobKey)
                        .StartAt(DateBuilder.FutureDate(30, IntervalUnit.Second))
                        .WithSimpleSchedule(schedule =>
                            schedule.WithIntervalInSeconds(30)
                                .RepeatForever()));
        });
        builder.Services.AddQuartzHostedService(); 
        
        builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();

        builder.Services.AddGrpcClient<Reserve.ReserveClient>("reserve", static options =>
        {
            options.Address = new Uri("https+http://catalogservice");
        })
        // Exponential backoff on Unavailable plus a default deadline (Grpc:Retry).
        .AddGrpcRetryPolicy();
        
        builder.Services.AddScoped<InventoryReservationService>();

        builder.AddRedisDistributedCache("cache");
        builder.Services.AddFusionCache()
            .WithStackExchangeRedisBackplane(options =>
                options.Configuration = builder.Configuration.GetConnectionString("cache"));
        builder.Services.AddScoped<ICacheService, CacheService>();
    }
}
