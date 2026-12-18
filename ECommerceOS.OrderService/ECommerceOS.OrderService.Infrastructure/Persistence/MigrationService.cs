using ECommerceOS.OrderService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ECommerceOS.OrderService.Infrastructure.Persistence;

internal sealed class MigrationService(
    IServiceProvider serviceProvider,
    IHostEnvironment environment,
    IConfiguration configuration,
    ILogger<MigrationService> logger
) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Applying database migrations...");

        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderDbContext>();

        // Recreating the schema is a local-development convenience only: outside Development
        // this would wipe production data on every container restart.
        if (ResetOnStartup)
        {
            await context.Database.EnsureDeletedAsync(cancellationToken);
        }

        // A failure stops the service from starting: it must not run on a schema it does not match.
        await DatabaseMigrator.MigrateAsync(context, UpgradeSql, cancellationToken);

        logger.LogInformation("Database migrations applied.");
    }

    /// <summary>Brings databases created before migrations were introduced up to the first migration.</summary>
    internal static readonly string[] UpgradeSql =
    [
        OutboxRetryPolicy.EnsureColumnSql("timestamp with time zone"),
        OrderStateConfiguration.EnsureTableSql
    ];

    private bool ResetOnStartup =>
        environment.IsDevelopment() && configuration.GetValue("Database:ResetOnStartup", true);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}