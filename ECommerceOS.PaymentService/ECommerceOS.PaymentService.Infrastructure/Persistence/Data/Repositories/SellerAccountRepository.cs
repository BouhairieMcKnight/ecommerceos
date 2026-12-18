using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Repositories;

public class SellerAccountRepository(PaymentDbContext dbContext) : ISellerAccountRepository
{
    public async Task<Result<SellerAccount>> GetByIdAsync(UserId id, CancellationToken ct = default)
    {
        var account = await dbContext.SellerAccounts.FirstOrDefaultAsync(a => a.Id == id, ct);

        return account is null
            ? Result<SellerAccount>.Failure(SellerAccountErrors.NotFound)
            : Result<SellerAccount>.Success(account);
    }

    public Task<SellerAccount?> GetByExternalAccountIdAsync(string externalAccountId, CancellationToken cancellationToken = default)
    {
        return dbContext.SellerAccounts.FirstOrDefaultAsync(a => a.ExternalAccountId == externalAccountId, cancellationToken);
    }

    public async Task<IReadOnlyList<SellerAccount>> GetManyAsync(IEnumerable<UserId> sellerIds, CancellationToken cancellationToken = default)
    {
        var ids = sellerIds.Distinct().ToList();
        return await dbContext.SellerAccounts.Where(a => ids.Contains(a.Id)).ToListAsync(cancellationToken);
    }

    public async Task AddAsync(SellerAccount entity, CancellationToken ct = default)
    {
        await dbContext.SellerAccounts.AddAsync(entity, ct);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(SellerAccount entity, CancellationToken ct = default)
    {
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(SellerAccount entity, CancellationToken ct = default)
    {
        dbContext.SellerAccounts.Remove(entity);
        await dbContext.SaveChangesAsync(ct);
    }
}
