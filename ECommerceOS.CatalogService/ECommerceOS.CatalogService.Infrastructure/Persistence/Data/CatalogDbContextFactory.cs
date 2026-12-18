using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ECommerceOS.CatalogService.Infrastructure.Persistence.Data;

/// <summary>Lets <c>dotnet ef</c> create migrations without starting the service. It does not connect.</summary>
internal sealed class CatalogDbContextFactory : IDesignTimeDbContextFactory<CatalogDbContext>
{
    private const string DesignTimeConnection = "Host=localhost;Database=catalogdb";

    public CatalogDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(DesignTimeConnection, options => options.MigrationsHistoryTable(HistoryRepository.DefaultTableName, "catalog"))
            .Options);
}
