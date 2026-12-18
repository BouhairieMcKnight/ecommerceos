using Address = ECommerceOS.Shared.ValueObjects.Address;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Configurations;

public class TransactionConfiguration : IEntityTypeConfiguration<Transaction>
{
    public void Configure(EntityTypeBuilder<Transaction> builder)
    {
        builder.ToTable("Transactions");
        builder.HasKey(trx => trx.Id);
        builder.Property(trx => trx.Id)
            .ValueGeneratedNever()
            .HasConversion(
                id => id.Value,
                value => new TransactionId(value));

        builder.Property(trx => trx.CustomerId)
            .ValueGeneratedNever()
            .IsRequired()
            .HasConversion(
                id => id.Value,
                value => new UserId(value));
        
        builder.Property(trx => trx.CustomerPaymentId)
            .ValueGeneratedNever()
            .IsRequired()
            .HasConversion(
                id => id.Value,
                value => new PaymentId(value));
        
        builder.Property(trx => trx.OrderId)
            .ValueGeneratedNever()
            .IsRequired()
            .HasConversion(
                id => id.Value,
                value => new OrderId(value));
        
        builder.Property(trx => trx.Status)
            .HasConversion(
                status => status.ToString(),
                str => Enum.Parse<TransactionStatus>(str));

        builder.OwnsMany(trx => trx.TransactionItems, items=>
        {
            items.ToTable("TransactionItems");
            items.WithOwner().HasForeignKey(item => item.TransactionId);
            items.HasKey(item => item.Id);
            items.Property(item => item.Id)
                .ValueGeneratedNever()
                .HasConversion(
                    id => id.Value,
                    id => new TransactionItemId(id));

            items.Property(item => item.SellerId)
                .ValueGeneratedNever()
                .HasConversion(
                    id => id.Value,
                    value => new UserId(value));

            items.Property(item => item.ProductId)
                .ValueGeneratedNever()
                .HasConversion(
                    id => id.Value,
                    value => new ProductId(value));

            items.Property(item => item.Amount)
                .HasConversion(
                    amount => amount.ToString(),
                    value => Money.Create(value));
        });

        builder.Property(trx => trx.ShippingAddress)
            .HasConversion(address => address.ToString(), value => Address.Create(value))
            .HasMaxLength(512);

        builder.Property(trx => trx.DisputeId).HasMaxLength(64);

        builder.OwnsMany(trx => trx.SellerSettlements, settlements =>
        {
            settlements.ToTable("seller_settlements");
            settlements.WithOwner().HasForeignKey(s => s.TransactionId);
            settlements.HasKey(s => s.Id);
            settlements.Property(s => s.Id).ValueGeneratedNever();

            settlements.Property(s => s.TransactionId)
                .HasConversion(id => id.Value, value => new TransactionId(value));

            settlements.Property(s => s.SellerId)
                .HasConversion(id => id.Value, value => new UserId(value));

            settlements.Property(s => s.Status)
                .HasConversion(status => status.ToString(), value => Enum.Parse<SettlementStatus>(value))
                .HasMaxLength(20);

            settlements.Property(s => s.Currency).HasMaxLength(3);
            settlements.Property(s => s.TransferId).HasMaxLength(64);
            settlements.Property(s => s.FailureReason).HasMaxLength(512);

            settlements.HasIndex(s => s.SellerId);
            settlements.HasIndex(s => new { s.TransactionId, s.SellerId }).IsUnique();
        });
        builder.Navigation(trx => trx.SellerSettlements).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.OwnsMany(trx => trx.Refunds, refunds =>
        {
            refunds.ToTable("transaction_refunds");
            refunds.WithOwner().HasForeignKey(r => r.TransactionId);
            refunds.HasKey(r => r.Id);
            refunds.Property(r => r.Id).ValueGeneratedNever().HasMaxLength(64);

            refunds.Property(r => r.TransactionId)
                .HasConversion(id => id.Value, value => new TransactionId(value));

            refunds.Property(r => r.RequestedBy)
                .HasConversion(id => id!.Value, value => new UserId(value));

            refunds.Property(r => r.Kind)
                .HasConversion(kind => kind.ToString(), value => Enum.Parse<RefundKind>(value))
                .HasMaxLength(16);

            refunds.Property(r => r.Reason).HasMaxLength(256);
        });
        builder.Navigation(trx => trx.Refunds).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(trx => trx.IsCaptured);
        builder.Ignore(trx => trx.IsDisputed);
        builder.Ignore(trx => trx.RefundableAmount);
        builder.Ignore(trx => trx.ItemsTotal);
        builder.Ignore(trx => trx.Currency);
        builder.Ignore(trx => trx.SettlementsAwaitingTransfer);
        builder.Ignore(trx => trx.SettlementsAwaitingReversal);

        builder.HasAlternateKey(trx => new { trx.CustomerId, trx.OrderId });
        builder.HasIndex(trx => trx.OrderId).IsUnique();

        // Transaction metadata is stored independently before the aggregate is created
        // (checkout session starts before webhook-driven transaction creation).
        builder.Ignore(trx => trx.TransactionMetadata);

        builder.Ignore(trx => trx.DomainEvents);
    }
}
