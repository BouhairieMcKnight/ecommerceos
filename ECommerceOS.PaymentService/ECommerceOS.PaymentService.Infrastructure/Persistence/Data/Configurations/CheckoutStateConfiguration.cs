using ECommerceOS.PaymentService.Infrastructure.StateMachines;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Configurations;

public sealed class CheckoutStateConfiguration : IEntityTypeConfiguration<CheckoutState>
{
    /// <summary>
    /// EnsureCreated does not add tables to a database that already exists, so MigrationService runs this too.
    /// Keep it in step with <see cref="Configure"/>.
    /// </summary>
    public const string EnsureTableSql =
        """
        CREATE TABLE IF NOT EXISTS checkout_sagas (
            correlation_id uuid NOT NULL,
            current_state character varying(64) NOT NULL,
            order_id uuid NOT NULL,
            customer_id uuid NOT NULL,
            total_amount bigint NOT NULL,
            capturable_amount bigint NOT NULL,
            currency character varying(3) NOT NULL,
            order_received boolean NOT NULL,
            payment_authorized boolean NOT NULL,
            cancel_reason text NULL,
            attempts integer NOT NULL,
            next_attempt_at timestamp with time zone NULL,
            CONSTRAINT "PK_checkout_sagas" PRIMARY KEY (correlation_id));
        CREATE INDEX IF NOT EXISTS "IX_checkout_sagas_next_attempt_at" ON checkout_sagas (next_attempt_at);
        """;

    public void Configure(EntityTypeBuilder<CheckoutState> builder)
    {
        builder.ToTable("checkout_sagas");
        builder.HasKey(s => s.CorrelationId);
        builder.Ignore(s => s.TransactionId);
        builder.Ignore(s => s.ValidateCapturable);
        builder.HasIndex(s => s.NextAttemptAt);

        builder.Property(s => s.CorrelationId).HasColumnName("correlation_id").ValueGeneratedNever();
        builder.Property(s => s.CurrentState).HasColumnName("current_state").HasMaxLength(64);
        builder.Property(s => s.OrderId).HasColumnName("order_id")
            .HasConversion(id => id.Value, value => new OrderId(value));
        builder.Property(s => s.CustomerId).HasColumnName("customer_id")
            .HasConversion(id => id.Value, value => new UserId(value));
        builder.Property(s => s.TotalAmount).HasColumnName("total_amount");
        builder.Property(s => s.CapturableAmount).HasColumnName("capturable_amount");
        builder.Property(s => s.Currency).HasColumnName("currency").HasMaxLength(3);
        builder.Property(s => s.OrderReceived).HasColumnName("order_received");
        builder.Property(s => s.PaymentAuthorized).HasColumnName("payment_authorized");
        builder.Property(s => s.CancelReason).HasColumnName("cancel_reason");
        builder.Property(s => s.Attempts).HasColumnName("attempts");
        builder.Property(s => s.NextAttemptAt).HasColumnName("next_attempt_at");
    }
}
