using ECommerceOS.Shared.Idempotency;
using ECommerceOS.Shared.Resilience;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.CatalogService.Infrastructure.CatalogServices;
using ECommerceOS.CatalogService.Infrastructure.External;
using ECommerceOS.CatalogService.Infrastructure.Images;
using ECommerceOS.CatalogService.Infrastructure.IServiceCollectionExtensions;
using ECommerceOS.CheckoutService;
using ECommerceOS.Shared.Contracts.Messaging.Catalog;
using Microsoft.AspNetCore.Builder;
using Quartz;

namespace ECommerceOS.CatalogService.Infrastructure;

public static class DependencyInjection
{
    public static void AddInfrastructure(this WebApplicationBuilder builder)
    {
        builder.Services.AddAvroRegistrations();
        builder.AddKafkaProducer<string, CatalogEvent>("kafka", (context, producerConfig) =>
        {
            var serializerConfig = new AvroSerializerConfig
            {
                AutoRegisterSchemas = true,
                SubjectNameStrategy = SubjectNameStrategy.Record
            };
            
            var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
            producerConfig.SetValueSerializer(new AvroSerializer<CatalogEvent>(schemaRegistryClient, serializerConfig));
        });
        builder.Services.AddMessaging();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddPersistence();
        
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

            // The schedule is not stored, so it also runs shortly after every start.
            var cleanupJobKey = new JobKey(nameof(IdempotencyCleanupJob));
            configure
                .AddJob<IdempotencyCleanupJob>(cleanupJobKey)
                .AddTrigger(trigger =>
                    trigger.ForJob(cleanupJobKey)
                        .StartAt(DateBuilder.FutureDate(1, IntervalUnit.Minute))
                        .WithSimpleSchedule(schedule =>
                            schedule.WithIntervalInHours(24)
                                .RepeatForever()));
        });
        builder.Services.AddQuartzHostedService();
        
        builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();
        builder.Services.AddScoped<ICacheService, CacheService>();
        builder.Services.AddScoped<ICartService, InventoryService>();
        builder.Services.AddScoped<IInventoryReservations, InventoryReservations>();
        builder.Services.AddScoped<ISkuService, SkuService>();
        builder.AddS3ImageStorage();

        builder.AddRedisDistributedCache("cache");
        builder.Services.AddFusionCache()
            .WithStackExchangeRedisBackplane(options =>
                options.Configuration = builder.Configuration.GetConnectionString("cache"));
        builder.Services.AddSession(options =>
        {
            options.IdleTimeout = TimeSpan.FromMinutes(30);
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
        });

        builder.Services.AddGrpcClient<Checkout.CheckoutClient>("checkout",static options =>
        {
            options.Address = new Uri("https+http://paymentservice");
        })
        // Exponential backoff on Unavailable plus a default deadline (Grpc:Retry).
        .AddGrpcRetryPolicy();

        builder.Services.AddScoped<ICheckoutCartService, CheckoutCartService>();
        
    }
}
