using ECommerceOS.PaymentService.Application.Sellers.Command.SyncSellerAccount;
using ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerAccount;
using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Sellers.Command.RefreshSellerAccount;

/// <summary>
/// Pulls the seller's account state from the provider instead of waiting for the webhook.
/// The frontend calls it when the seller returns from onboarding.
/// </summary>
public sealed record RefreshSellerAccountCommand(UserId? SellerId) : ICommand<SellerAccountResponse>;

public sealed class RefreshSellerAccountCommandHandler(
    ISellerAccountRepository sellerAccountRepository,
    IPayoutGateway payoutGateway,
    ISender sender)
    : ICommandHandler<RefreshSellerAccountCommand, SellerAccountResponse>
{
    public async Task<Result<SellerAccountResponse>> Handle(
        RefreshSellerAccountCommand request,
        CancellationToken cancellationToken)
    {
        if (request.SellerId is null)
        {
            return Result<SellerAccountResponse>.Failure(SellerAccountErrors.NotFound);
        }

        var account = await sellerAccountRepository.GetByIdAsync(request.SellerId, cancellationToken);
        if (!account.IsSuccess)
        {
            return Result<SellerAccountResponse>.Failure(account.Error!);
        }

        var snapshot = await payoutGateway.GetAccountAsync(account.Value!.ExternalAccountId, cancellationToken);
        if (!snapshot.IsSuccess)
        {
            return Result<SellerAccountResponse>.Failure(snapshot.Error!);
        }

        var synced = await sender.Send(new SyncSellerAccountCommand(snapshot.Value!), cancellationToken);
        if (!synced.IsSuccess)
        {
            return Result<SellerAccountResponse>.Failure(synced.Error!);
        }

        return await sender.Send(new GetSellerAccountQuery(request.SellerId), cancellationToken);
    }
}
