using ECommerceOS.CatalogService.Domain.Inventory;

namespace ECommerceOS.CatalogService.Infrastructure.Persistence.Data.Configurations;

internal sealed class InventoryReservationConfiguration : IEntityTypeConfiguration<InventoryReservation>
{
    /// <summary>
    /// EnsureCreated does not add tables to a database that already exists, so MigrationService runs this too.
    /// Keep it in step with <see cref="Configure"/>.
    /// </summary>
    public const string EnsureTableSql =
        """
        CREATE TABLE IF NOT EXISTS inventory_reservations (
            order_id uuid NOT NULL,
            product_id uuid NOT NULL,
            quantity integer NOT NULL,
            reserved_on timestamp with time zone NOT NULL,
            completed_on timestamp with time zone NULL,
            released_on timestamp with time zone NULL,
            CONSTRAINT "PK_inventory_reservations" PRIMARY KEY (order_id, product_id))
        """;

    public void Configure(EntityTypeBuilder<InventoryReservation> builder)
    {
        builder.ToTable("inventory_reservations");
        builder.HasKey(r => new { r.OrderId, r.ProductId });

        builder.Property(r => r.OrderId)
            .HasColumnName("order_id")
            .HasConversion(id => id.Value, value => new OrderId(value));
        builder.Property(r => r.ProductId)
            .HasColumnName("product_id")
            .HasConversion(id => id.Value, value => new ProductId(value));
        builder.Property(r => r.Quantity).HasColumnName("quantity");
        builder.Property(r => r.ReservedOn).HasColumnName("reserved_on");
        builder.Property(r => r.CompletedOn).HasColumnName("completed_on");
        builder.Property(r => r.ReleasedOn).HasColumnName("released_on");
    }
}
