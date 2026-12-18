using ECommerceOS.CatalogService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.Shared.Contracts.Messaging;
using Microsoft.EntityFrameworkCore;

namespace ECommerceOS.CatalogService.Infrastructure.Persistence.Data;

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
        var context = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();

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
            await context.Database.ExecuteSqlRawAsync(InventoryReservationConfiguration.EnsureTableSql, cancellationToken);
            await context.Database.ExecuteSqlRawAsync(ProductConfiguration.EnsureImagesTableSql, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error occured during migration");
        }
        
        if (!ResetOnStartup)
        {
            logger.LogInformation("Database migrations applied.");
            return;
        }

        var sku = Sku.Create("SKU000000000001") ?? throw new InvalidOperationException("Invalid seed SKU.");
        var price = Money.Create(Currency.Usd, 29.99m) ?? throw new InvalidOperationException("Invalid seed money.");
        var productResult = Product.Create(
            sellerId: new UserId(Guid.NewGuid()),
            price: price,
            sku: sku,
            name: "Seed Product",
            description: "Default seeded product for local development.",
            quantity: 100,
            productId: new ProductId(Guid.NewGuid()));

        await context.Products.AddAsync(productResult.Value!, cancellationToken).ConfigureAwait(false);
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