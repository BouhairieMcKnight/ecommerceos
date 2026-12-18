using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace ECommerceOS.Shared.Persistence;

public static class DatabaseMigrator
{
    /// <summary>
    /// Creates the database if needed and applies the migrations it does not have yet.
    /// Databases from before migrations were introduced (created by EnsureCreated) have the tables but no history.
    /// For those, <paramref name="upgradeSql"/> adds what later versions introduced, and the first migration is
    /// recorded as applied without running it. The statements must be safe to run on an up-to-date database.
    /// </summary>
    public static async Task MigrateAsync(
        DbContext context, IReadOnlyCollection<string> upgradeSql, CancellationToken cancellationToken = default)
    {
        var history = context.GetService<IHistoryRepository>();

        if (await context.GetService<IRelationalDatabaseCreator>().ExistsAsync(cancellationToken)
            // Not IHistoryRepository.ExistsAsync: Npgsql's returns true even when the table is missing.
            && !(await context.Database.GetAppliedMigrationsAsync(cancellationToken)).Any()
            && await HasTablesAsync(context, cancellationToken))
        {
            var first = new HistoryRow(context.Database.GetMigrations().First(), ProductInfo.GetVersion());
            string[] statements = [.. upgradeSql, history.GetCreateIfNotExistsScript(), history.GetInsertScript(first)];

            // One command, so PostgreSQL applies all of it or nothing.
            await context.Database.ExecuteSqlRawAsync(
                string.Join('\n', statements.Select(sql => sql.TrimEnd().TrimEnd(';') + ";")), cancellationToken);
        }

        await context.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Every service has had the outbox table since its first version.</summary>
    private static Task<bool> HasTablesAsync(DbContext context, CancellationToken cancellationToken) =>
        context.Database
            .SqlQueryRaw<bool>("""SELECT to_regclass('public.outbox_messages') IS NOT NULL AS "Value" """)
            .SingleAsync(cancellationToken);
}
