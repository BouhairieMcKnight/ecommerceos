using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Transactions.Command.StartTransaction;

public class StartTransactionCommandHandler(
    ITransactionService transactionService,
    ISellerAccountRepository sellerAccountRepository)
    : ICommandHandler<StartTransactionCommand, string>
{
    public async Task<Result<string>> Handle(
        StartTransactionCommand request,
        CancellationToken cancellationToken)
    {
        var items = request.CheckoutDtos.ToList();
        if (items.Count == 0)
        {
            return Result<string>.Failure(TransactionErrors.NoItems);
        }

        // Every seller in the cart must be able to receive their share before the buyer is charged.
        var sellerIds = items.Select(item => item.SellerId).Distinct().ToList();
        var accounts = (await sellerAccountRepository.GetManyAsync(sellerIds, cancellationToken))
            .ToDictionary(account => account.Id);

        var notReady = sellerIds
            .Where(id => !accounts.TryGetValue(id, out var account) || !account.CanReceiveFunds)
            .Select(SellerAccountErrors.CannotReceiveFunds)
            .ToArray();

        if (notReady.Length > 0)
        {
            return Result<string>.Failure(notReady[0]);
        }

        var clientSecret = await transactionService.CreateCheckoutAsync(
            request.UserId!,
            items,
            cancellationToken);

        return Result<string>.Success(clientSecret);
    }
}
