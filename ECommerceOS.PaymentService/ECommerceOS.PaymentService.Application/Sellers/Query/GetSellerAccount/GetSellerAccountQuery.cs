using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerAccount;

public sealed record GetSellerAccountQuery(UserId? SellerId) : IQuery<SellerAccountResponse>;

public sealed record SellerAccountResponse(
    Guid SellerId,
    string Status,
    bool ChargesEnabled,
    bool PayoutsEnabled,
    bool DetailsSubmitted,
    string Country,
    string? DisabledReason);

public sealed class GetSellerAccountQueryHandler(ISellerAccountRepository sellerAccountRepository)
    : IQueryHandler<GetSellerAccountQuery, SellerAccountResponse>
{
    public async Task<Result<SellerAccountResponse>> Handle(GetSellerAccountQuery request, CancellationToken cancellationToken)
    {
        if (request.SellerId is null)
        {
            return Result<SellerAccountResponse>.Failure(SellerAccountErrors.NotFound);
        }

        var account = await sellerAccountRepository.GetByIdAsync(request.SellerId, cancellationToken);

        return account.Match(
            a => Result<SellerAccountResponse>.Success(new SellerAccountResponse(
                a.Id.Value,
                a.Status.ToString(),
                a.ChargesEnabled,
                a.PayoutsEnabled,
                a.DetailsSubmitted,
                a.Country,
                a.DisabledReason)),
            Result<SellerAccountResponse>.Failure);
    }
}
