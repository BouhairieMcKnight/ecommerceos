using ECommerceOS.Shared.Idempotency;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Infrastructure.Caching;
using ECommerceOS.PaymentService.Infrastructure.External.Cognito;
using ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;
using ECommerceOS.PaymentService.Infrastructure.Idempotency;
using ECommerceOS.PaymentService.Infrastructure.Background;
using ECommerceOS.PaymentService.Infrastructure.ServiceCollectionExtensions;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using Microsoft.AspNetCore.Builder;
using Quartz;

namespace ECommerceOS.PaymentService.Infrastructure;

public static class DependencyInjection
{
    public static void AddInfrastructure(this WebApplicationBuilder builder)
    {
        builder.Services.ConfigureOptions<StripeSettingsSetup>();
        builder.Services.ConfigureOptions<StripeClientOptionsSetup>();

        // Stripe API client with retries and backoff (see StripeHttpClient).
        builder.Services.AddStripeClient();
        
        
        builder.AddPersistence();
        builder.Services.AddAvroSerialization();
        
        builder.AddKafkaProducer<string, IIntegrationEvent>("kafka", (context, producerConfig) =>
        {
            var serializerConfig = new AvroSerializerConfig
            {
                AutoRegisterSchemas = true,
                SubjectNameStrategy = SubjectNameStrategy.Record
            };
            
            var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
            producerConfig.SetValueSerializer(new AvroSerializer<IIntegrationEvent>(schemaRegistryClient, serializerConfig));
        });

        builder.AddKafkaProducer<string, PaymentEvent>("kafka", (context, producerConfig) =>
        {
            var serializerConfig = new AvroSerializerConfig
            {
                AutoRegisterSchemas = true,
                SubjectNameStrategy = SubjectNameStrategy.Record
            };
            
            var schemaRegistryClient = context.GetRequiredService<ISchemaRegistryClient>();
            producerConfig.SetValueSerializer(new AvroSerializer<PaymentEvent>(schemaRegistryClient, serializerConfig));
        });
        
        builder.Services.AddMessaging();
        
        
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

            var settlementJobKey = new JobKey(nameof(SettlementRetryJob));
            configure
                .AddJob<SettlementRetryJob>(settlementJobKey)
                .AddTrigger(trigger =>
                    trigger.ForJob(settlementJobKey)
                        .StartAt(DateBuilder.FutureDate(1, IntervalUnit.Minute))
                        .WithSimpleSchedule(schedule =>
                            schedule.WithIntervalInMinutes(5)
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
        
        builder.Services.AddOptions<MarketplaceOptions>()
            .Bind(builder.Configuration.GetSection(MarketplaceOptions.SectionName))
            .Validate(o => o.PlatformFeePercent is >= 0 and <= 100, "Marketplace:PlatformFeePercent must be between 0 and 100")
            .ValidateOnStart();

        builder.AddCognitoUserDirectory();
        builder.Services.AddScoped<StripeCustomers>();
        builder.Services.AddScoped<IPaymentService, StripePaymentService>();
        builder.Services.AddScoped<IPayoutGateway, StripePayoutGateway>();
        builder.Services.AddScoped<ITransactionService, StripeTransactionService>();
        builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();
        builder.Services.AddScoped<ICacheService, CacheService>();
        

        builder.Services.AddScoped<StripeProcessor>();
        builder.Services.AddScoped<SessionService>();
        builder.Services.AddScoped<RefundService>();
        builder.Services.AddScoped<PaymentIntentService>();
        builder.Services.AddScoped<SetupIntentService>();
        builder.Services.AddScoped<CustomerService>();
        builder.Services.AddScoped<PaymentMethodService>();
        builder.Services.AddScoped<AccountService>();
        builder.Services.AddScoped<AccountLinkService>();
        builder.Services.AddScoped<AccountLoginLinkService>();
        builder.Services.AddScoped<BalanceService>();
        builder.Services.AddScoped<TransferService>();
        builder.Services.AddScoped<TransferReversalService>();
        builder.Services.AddScoped<StripePaymentService>();
        builder.Services.AddScoped<IStripeWebhookService, StripeWebhookService>();
        
        // "cache" is the Redis resource name in the AppHost and in the AWS deployment.
        builder.AddRedisDistributedCache("cache");
        builder.Services.AddFusionCache()
            .WithStackExchangeRedisBackplane(options =>
                options.Configuration = builder.Configuration.GetConnectionString("cache"));
    }
}
