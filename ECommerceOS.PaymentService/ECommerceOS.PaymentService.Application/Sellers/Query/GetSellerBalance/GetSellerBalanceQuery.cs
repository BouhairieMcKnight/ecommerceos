using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerBalance;

/// <summary>The seller's balance held by the provider: available (ready to pay out) and pending.</summary>
public sealed record GetSellerBalanceQuery(UserId? SellerId) : IQuery<SellerBalance>;

public sealed class GetSellerBalanceQueryHandler(
    ISellerAccountRepository sellerAccountRepository,
    IPayoutGateway payoutGateway)
    : IQueryHandler<GetSellerBalanceQuery, SellerBalance>
{
    public async Task<Result<SellerBalance>> Handle(GetSellerBalanceQuery request, CancellationToken cancellationToken)
    {
        if (request.SellerId is null)
        {
            return Result<SellerBalance>.Failure(SellerAccountErrors.NotFound);
        }

        var account = await sellerAccountRepository.GetByIdAsync(request.SellerId, cancellationToken);
        if (!account.IsSuccess)
        {
            return Result<SellerBalance>.Failure(account.Error!);
        }

        return await payoutGateway.GetBalanceAsync(account.Value!.ExternalAccountId, cancellationToken);
    }
}
