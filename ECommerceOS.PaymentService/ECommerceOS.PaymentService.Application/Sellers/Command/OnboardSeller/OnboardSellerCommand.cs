using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Domain.Sellers;
using Microsoft.Extensions.Options;

namespace ECommerceOS.PaymentService.Application.Sellers.Command.OnboardSeller;

/// <summary>
/// Creates the seller's payout account on first call and gives the user the Seller role, then returns a hosted onboarding link
/// (identity verification and bank details). Calling it again returns a fresh link, because links are single-use.
/// </summary>
public sealed record OnboardSellerCommand(UserId? SellerId, string? Email, string? Country) : ICommand<OnboardSellerResponse>;

public sealed record OnboardSellerResponse(string OnboardingUrl, string Status);

public sealed class OnboardSellerCommandValidator : AbstractValidator<OnboardSellerCommand>
{
    public OnboardSellerCommandValidator()
    {
        RuleFor(c => c.SellerId).NotNull().WithMessage("Seller id is required");
        RuleFor(c => c.Country)
            .Length(2)
            .When(c => !string.IsNullOrEmpty(c.Country))
            .WithMessage("Country must be a two-letter ISO code");
        RuleFor(c => c.Email)
            .EmailAddress()
            .When(c => !string.IsNullOrEmpty(c.Email));
    }
}

public sealed class OnboardSellerCommandHandler(
    ISellerAccountRepository sellerAccountRepository,
    IPayoutGateway payoutGateway,
    IUserDirectory users,
    IOptions<MarketplaceOptions> marketplaceOptions)
    : ICommandHandler<OnboardSellerCommand, OnboardSellerResponse>
{
    public async Task<Result<OnboardSellerResponse>> Handle(
        OnboardSellerCommand request,
        CancellationToken cancellationToken)
    {
        var sellerId = request.SellerId!;
        var existing = await sellerAccountRepository.GetByIdAsync(sellerId, cancellationToken);

        SellerAccount account;
        if (existing.IsSuccess)
        {
            account = existing.Value!;
        }
        else
        {
            var country = string.IsNullOrWhiteSpace(request.Country)
                ? marketplaceOptions.Value.DefaultSellerCountry
                : request.Country;

            var email = string.IsNullOrWhiteSpace(request.Email)
                ? (await users.GetContactAsync(sellerId, cancellationToken)).Email
                : request.Email;

            var externalId = await payoutGateway.CreateConnectedAccountAsync(
                sellerId, email, country, cancellationToken);
            if (!externalId.IsSuccess)
            {
                return Result<OnboardSellerResponse>.Failure(externalId.Error!);
            }

            var created = SellerAccount.Create(sellerId, externalId.Value!, country);
            if (!created.IsSuccess)
            {
                return Result<OnboardSellerResponse>.Failure(created.Error!);
            }

            account = created.Value!;
            await sellerAccountRepository.AddAsync(account, cancellationToken);
        }

        // Every time, in case an earlier call stopped after saving the account.
        await users.AddToSellersAsync(sellerId, cancellationToken);

        var link = await payoutGateway.CreateOnboardingLinkAsync(account.ExternalAccountId, cancellationToken);

        return link.Match(
            url => Result<OnboardSellerResponse>.Success(new OnboardSellerResponse(url, account.Status.ToString())),
            Result<OnboardSellerResponse>.Failure);
    }
}
