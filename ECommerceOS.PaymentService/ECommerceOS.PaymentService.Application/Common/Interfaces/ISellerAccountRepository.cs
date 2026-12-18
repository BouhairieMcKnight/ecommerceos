using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

public interface ISellerAccountRepository : IRepository<SellerAccount, UserId>
{
    Task<SellerAccount?> GetByExternalAccountIdAsync(string externalAccountId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SellerAccount>> GetManyAsync(IEnumerable<UserId> sellerIds, CancellationToken cancellationToken = default);
}
