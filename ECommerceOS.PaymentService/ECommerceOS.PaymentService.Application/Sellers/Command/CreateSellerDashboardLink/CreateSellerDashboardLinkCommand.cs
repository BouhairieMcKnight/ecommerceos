using ECommerceOS.PaymentService.Domain.Sellers;

namespace ECommerceOS.PaymentService.Application.Sellers.Command.CreateSellerDashboardLink;

/// <summary>One-time link to the seller's hosted dashboard, where they see payouts and manage bank details.</summary>
public sealed record CreateSellerDashboardLinkCommand(UserId? SellerId) : ICommand<string>;

public sealed class CreateSellerDashboardLinkCommandHandler(
    ISellerAccountRepository sellerAccountRepository,
    IPayoutGateway payoutGateway)
    : ICommandHandler<CreateSellerDashboardLinkCommand, string>
{
    public async Task<Result<string>> Handle(CreateSellerDashboardLinkCommand request, CancellationToken cancellationToken)
    {
        if (request.SellerId is null)
        {
            return Result<string>.Failure(SellerAccountErrors.NotFound);
        }

        var account = await sellerAccountRepository.GetByIdAsync(request.SellerId, cancellationToken);
        if (!account.IsSuccess)
        {
            return Result<string>.Failure(account.Error!);
        }

        if (!account.Value!.DetailsSubmitted)
        {
            return Result<string>.Failure(SellerAccountErrors.CannotReceiveFunds(request.SellerId));
        }

        return await payoutGateway.CreateDashboardLinkAsync(account.Value.ExternalAccountId, cancellationToken);
    }
}
