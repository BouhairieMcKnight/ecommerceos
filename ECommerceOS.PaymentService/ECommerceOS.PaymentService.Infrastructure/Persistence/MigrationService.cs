using ECommerceOS.PaymentService.Infrastructure.Idempotency;
using ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.Shared.Contracts.Messaging;
using Microsoft.EntityFrameworkCore;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence;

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
        var context = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();

        try
        {
            // Recreating the schema is a local-development convenience only: outside Development
            // this would wipe production data on every container restart.
            if (ResetOnStartup)
            {
                context.Database.EnsureDeleted();
            }

            context.Database.EnsureCreated();
            // EnsureCreated leaves existing tables alone, so add columns introduced since the table was created.
            var nextAttemptColumn = context.Model.FindEntityType(typeof(OutboxMessage))!
                .FindProperty(nameof(OutboxMessage.NextAttemptAt))!.GetColumnType();
            await context.Database.ExecuteSqlRawAsync(OutboxRetryPolicy.EnsureColumnSql(nextAttemptColumn), cancellationToken);
            await context.Database.ExecuteSqlRawAsync(IdempotencyService.EnsureResponseColumnSql, cancellationToken);
            await context.Database.ExecuteSqlRawAsync(CheckoutStateConfiguration.EnsureTableSql, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error occured during migration");
        }
        
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Database migrations applied.");
    }

    private bool ResetOnStartup =>
        environment.IsDevelopment() && configuration.GetValue("Database:ResetOnStartup", true);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}