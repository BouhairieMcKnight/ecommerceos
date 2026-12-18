using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence;

/// <summary>Lets <c>dotnet ef</c> create migrations without starting the service. It does not connect.</summary>
internal sealed class PaymentDbContextFactory : IDesignTimeDbContextFactory<PaymentDbContext>
{
    private const string DesignTimeConnection = "Host=localhost;Database=paymentdb";

    public PaymentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PaymentDbContext>()
            .UseNpgsql(DesignTimeConnection)
            .Options);
}
