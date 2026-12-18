using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ECommerceOS.OrderService.Infrastructure.Persistence;

/// <summary>Lets <c>dotnet ef</c> create migrations without starting the service. It does not connect.</summary>
internal sealed class OrderDbContextFactory : IDesignTimeDbContextFactory<OrderDbContext>
{
    private const string DesignTimeConnection = "Host=localhost;Database=orderdb";

    public OrderDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<OrderDbContext>()
            .UseNpgsql(DesignTimeConnection, options => options.MigrationsHistoryTable(HistoryRepository.DefaultTableName, "order"))
            .Options);
}
