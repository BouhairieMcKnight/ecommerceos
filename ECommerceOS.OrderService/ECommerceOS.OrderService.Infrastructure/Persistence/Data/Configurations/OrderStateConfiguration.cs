using ECommerceOS.OrderService.Infrastructure.StateMachines;
using ECommerceOS.Shared.DTOs;

namespace ECommerceOS.OrderService.Infrastructure.Persistence.Data.Configurations;

public sealed class OrderStateConfiguration : IEntityTypeConfiguration<OrderState>
{
    /// <summary>
    /// EnsureCreated does not add tables to a database that already exists, so MigrationService runs this too.
    /// Keep it in step with <see cref="Configure"/>.
    /// </summary>
    public const string EnsureTableSql =
        """
        CREATE TABLE IF NOT EXISTS order_sagas (
            correlation_id uuid NOT NULL,
            current_state character varying(64) NOT NULL,
            customer_id uuid NOT NULL,
            transaction_id uuid NOT NULL,
            shipping_address jsonb NOT NULL,
            items jsonb NOT NULL,
            payment_outcome character varying(64) NOT NULL,
            failure_reason text NULL,
            attempts integer NOT NULL,
            next_attempt_at timestamp with time zone NULL,
            CONSTRAINT "PK_order_sagas" PRIMARY KEY (correlation_id));
        CREATE INDEX IF NOT EXISTS "IX_order_sagas_next_attempt_at" ON order_sagas (next_attempt_at);
        """;

    public void Configure(EntityTypeBuilder<OrderState> builder)
    {
        builder.ToTable("order_sagas");
        builder.HasKey(s => s.CorrelationId);
        builder.Ignore(s => s.OrderId);
        builder.HasIndex(s => s.NextAttemptAt);

        builder.Property(s => s.CorrelationId).HasColumnName("correlation_id").ValueGeneratedNever();
        builder.Property(s => s.CurrentState).HasColumnName("current_state").HasMaxLength(64);
        builder.Property(s => s.CustomerId).HasColumnName("customer_id")
            .HasConversion(id => id.Value, value => new UserId(value));
        builder.Property(s => s.TransactionId).HasColumnName("transaction_id")
            .HasConversion(id => id.Value, value => new TransactionId(value));
        // Address.ToString() joins with commas, which an address can contain itself.
        builder.Property(s => s.ShippingAddress).HasColumnName("shipping_address").HasColumnType("jsonb")
            .HasConversion(address => ToJson(address), json => FromJson<Address>(json));
        builder.Property(s => s.CheckoutDtos).HasColumnName("items").HasColumnType("jsonb")
            .HasConversion(
                items => ToJson(items),
                json => FromJson<List<CheckoutDto>>(json),
                new ValueComparer<List<CheckoutDto>>(
                    (a, b) => ToJson(a) == ToJson(b),
                    items => ToJson(items).GetHashCode(),
                    items => FromJson<List<CheckoutDto>>(ToJson(items))));
        builder.Property(s => s.Status).HasColumnName("payment_outcome").HasMaxLength(64);
        builder.Property(s => s.FailureReason).HasColumnName("failure_reason");
        builder.Property(s => s.Attempts).HasColumnName("attempts");
        builder.Property(s => s.NextAttemptAt).HasColumnName("next_attempt_at");
    }

    private static string ToJson<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Default);
    private static T FromJson<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Default)!;
}
