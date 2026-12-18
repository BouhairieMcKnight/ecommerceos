using MassTransit.Transports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerceOS.Checkout.Tests;

/// <summary>Builds each service's production bus and Kafka rider (without connecting), which fails if a saga or consumer is not wired up.</summary>
public sealed class MessagingRegistrationTests
{
    public static TheoryData<string, Action<IServiceCollection>> Services() => new()
    {
        { "catalog", CatalogService.Infrastructure.IServiceCollectionExtensions.MessagingRegistrationExtensions.AddMessaging },
        { "order", OrderService.Infrastructure.IServiceCollectionExtensions.MessagingExtension.AddMessagingServices },
        { "payment", PaymentService.Infrastructure.ServiceCollectionExtensions.AddMessagingExtension.AddMessaging }
    };

    [Theory]
    [MemberData(nameof(Services))]
    public async Task ProductionMessaging_CanBeBuilt(string service, Action<IServiceCollection> addMessaging)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = "localhost:1" }).Build());
        services.AddSingleton(FakeSchemaRegistry.Create());
        addMessaging(services);
        await using var provider = services.BuildServiceProvider();

        Assert.True(provider.GetRequiredService<IBusInstance>() is not null, service);

        // Checkout progress must never fall back to memory.
        var sagaStores = services
            .Where(d => d.ServiceType.Name.StartsWith("ISagaRepositoryContextFactory"))
            .Select(d => d.ImplementationType?.Name ?? "factory")
            .ToList();
        Assert.Equal(service != "catalog", sagaStores.Count > 0);
        Assert.All(sagaStores, name => Assert.StartsWith("EntityFramework", name));

        if (service == "payment")
        {
            // The Stripe webhook waits for the checkout's answer through this client.
            await using var scope = provider.CreateAsyncScope();
            Assert.NotNull(scope.ServiceProvider
                .GetRequiredService<MassTransit.IRequestClient<PaymentService.Infrastructure.StateMachines.PaymentIntentCapturable>>());
        }
    }
}
