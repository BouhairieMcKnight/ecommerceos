namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

public interface ITransactionRepository : IRepository<Transaction, TransactionId>
{
    Task<bool> VerifyTransactionAsync(TransactionId transactionId, UserId userId, CancellationToken cancellationToken = default);

    /// <summary>Captured transactions with a seller transfer or transfer reversal still outstanding.</summary>
    Task<IReadOnlyList<TransactionId>> GetTransactionsNeedingSettlementAsync(int max, CancellationToken cancellationToken = default);

    IQueryable<SellerSettlement> QuerySettlementsBySeller(UserId sellerId);
}