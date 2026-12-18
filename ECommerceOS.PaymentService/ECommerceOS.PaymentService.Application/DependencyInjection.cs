using ECommerceOS.Shared.Idempotency;
using ECommerceOS.PaymentService.Application.Common.Behaviors;
using ECommerceOS.PaymentService.Application.Transactions.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerceOS.PaymentService.Application;

public static class DependencyInjection
{
    public static void AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly);
        services.AddMediatR(config =>
        {
            config.RegisterServicesFromAssemblyContaining(typeof(DependencyInjection));
            config.AddOpenBehavior(typeof(LoggingBehavior<,>));
            config.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
            config.AddOpenBehavior(typeof(ValidationBehavior<,>));
            config.AddOpenBehavior(typeof(QueryCachingBehavior<,>));
        });
        services.AddScoped<SettlementExecutor>();
    }
}
