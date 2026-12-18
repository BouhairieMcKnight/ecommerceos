using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.OrderService.Infrastructure.Persistence;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.Shared.Contracts.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using CatalogMigrations = ECommerceOS.CatalogService.Infrastructure.Persistence.Data.MigrationService;
using OrderMigrations = ECommerceOS.OrderService.Infrastructure.Persistence.MigrationService;
using PaymentMigrations = ECommerceOS.PaymentService.Infrastructure.Persistence.MigrationService;

namespace ECommerceOS.Checkout.Tests;

/// <summary>Runs the services' own startup migration, as in Production.</summary>
public sealed class MigrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    public static TheoryData<string> Services => ["catalog", "order", "payment"];

    /// <summary>Fails when the model was changed without <c>dotnet ef migrations add</c>.</summary>
    [Theory, MemberData(nameof(Services))]
    public void Migrations_MatchTheModel(string service)
    {
        using var db = Context(service, "Host=unused");
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory, MemberData(nameof(Services))]
    public async Task DatabaseFromBeforeMigrations_KeepsItsDataAndGetsTheSameSchema(string service)
    {
        var (fresh, old) = (NewDatabase(), NewDatabase());
        try
        {
            await StartAsync(service, fresh);

            var message = Guid.NewGuid();
            await using (var db = Context(service, old))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync(UndoUpgrades(service));
                await db.Database.ExecuteSqlAsync(
                    $"INSERT INTO outbox_messages (message_id, type, integration_event, attempts, created_at) VALUES ({message}, 'Test', {new byte[] { 1 }}, 0, now())");
            }

            await StartAsync(service, old);
            await StartAsync(service, old); // A restart changes nothing.

            Assert.Equal(await DescribeAsync(fresh), await DescribeAsync(old));
            await using var upgraded = Context(service, old);
            Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync());
            Assert.Equal(message, (await upgraded.Set<OutboxMessage>().SingleAsync()).MessageId);
        }
        finally
        {
            foreach (var connection in new[] { fresh, old })
            {
                await using var db = Context(service, connection);
                await db.Database.EnsureDeletedAsync();
            }
        }
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Service_DoesNotStart_WhenMigratingFails(string service) =>
        await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(service, "Host=127.0.0.1;Port=1;Database=x;Username=x;Timeout=2"));

    /// <summary>Takes away what MigrationService.UpgradeSql adds, to get a database of the oldest version.</summary>
    private static string UndoUpgrades(string service) =>
        "ALTER TABLE outbox_messages DROP COLUMN next_attempt_at;" + service switch
        {
            "catalog" => """ALTER TABLE idempotency_requests DROP COLUMN "Response"; DROP TABLE inventory_reservations; DROP TABLE product_images;""",
            "order" => "DROP TABLE order_sagas;",
            _ => "ALTER TABLE idempotent_requests DROP COLUMN response; DROP TABLE checkout_sagas;"
        };

    private string NewDatabase() =>
        new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = $"migrate_{Guid.NewGuid():N}", Pooling = false }.ToString();

    private static DbContext Context(string service, string connection)
    {
        DbContext db = service switch
        {
            "catalog" => new CatalogDbContextFactory().CreateDbContext([]),
            "order" => new OrderDbContextFactory().CreateDbContext([]),
            _ => new PaymentDbContextFactory().CreateDbContext([])
        };
        db.Database.SetConnectionString(connection);
        return db;
    }

    private static async Task StartAsync(string service, string connection)
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => (CatalogDbContext)Context("catalog", connection))
            .AddScoped(_ => (OrderDbContext)Context("order", connection))
            .AddScoped(_ => (PaymentDbContext)Context("payment", connection))
            .BuildServiceProvider();
        var environment = new HostingEnvironment { EnvironmentName = Environments.Production };
        var configuration = new ConfigurationBuilder().Build();

        IHostedService migrations = service switch
        {
            "catalog" => new CatalogMigrations(services, environment, configuration, NullLogger<CatalogMigrations>.Instance),
            "order" => new OrderMigrations(services, environment, configuration, NullLogger<OrderMigrations>.Instance),
            _ => new PaymentMigrations(services, environment, configuration, NullLogger<PaymentMigrations>.Instance)
        };
        await migrations.StartAsync(CancellationToken.None);
    }

    /// <summary>Every column, index and constraint, except column order: added columns come last.</summary>
    private static async Task<string> DescribeAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
                SELECT concat_ws(' ', table_schema, table_name, column_name, data_type, character_maximum_length,
                    is_nullable, column_default, is_identity) AS line
                FROM information_schema.columns WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
                UNION ALL SELECT indexdef FROM pg_indexes WHERE schemaname NOT IN ('pg_catalog', 'information_schema')
                UNION ALL SELECT concat_ws(' ', conrelid::regclass, conname, pg_get_constraintdef(oid))
                FROM pg_constraint WHERE conrelid <> 0 AND connamespace = 'public'::regnamespace) lines
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
