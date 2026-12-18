using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Configurations;

public class SellerAccountConfiguration : IEntityTypeConfiguration<SellerAccount>
{
    public void Configure(EntityTypeBuilder<SellerAccount> builder)
    {
        builder.ToTable("seller_accounts");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Id)
            .ValueGeneratedNever()
            .HasConversion(id => id.Value, value => new UserId(value));

        builder.Property(a => a.ExternalAccountId)
            .HasMaxLength(64)
            .IsRequired();

        builder.HasIndex(a => a.ExternalAccountId).IsUnique();

        builder.Property(a => a.Country)
            .HasMaxLength(2)
            .IsRequired();

        builder.Property(a => a.Status)
            .HasConversion(status => status.ToString(), value => Enum.Parse<SellerAccountStatus>(value))
            .HasMaxLength(16);

        builder.Property(a => a.DisabledReason).HasMaxLength(256);

        builder.Ignore(a => a.DomainEvents);
        builder.Ignore(a => a.CanReceiveFunds);
    }
}
