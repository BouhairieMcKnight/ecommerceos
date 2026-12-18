namespace ECommerceOS.PaymentService.Application.Sellers.Command.SyncSellerAccount;

/// <summary>Applies an account snapshot pushed by the provider (Stripe's account.updated webhook).</summary>
public sealed record SyncSellerAccountCommand(SellerAccountSnapshot Snapshot, bool Deauthorized = false) : ICommand;

public sealed class SyncSellerAccountCommandHandler(
    ISellerAccountRepository sellerAccountRepository,
    ILogger<SyncSellerAccountCommandHandler> logger)
    : ICommandHandler<SyncSellerAccountCommand>
{
    public async Task<Result> Handle(SyncSellerAccountCommand request, CancellationToken cancellationToken)
    {
        var account = await sellerAccountRepository.GetByExternalAccountIdAsync(
            request.Snapshot.ExternalAccountId, cancellationToken);

        if (account is null)
        {
            // Not created through this platform (or created by another environment sharing the Stripe account).
            logger.LogInformation("Ignoring update for unknown connected account {AccountId}",
                request.Snapshot.ExternalAccountId);
            return Result.Success();
        }

        var result = request.Deauthorized
            ? account.Deauthorize()
            : account.UpdateCapabilities(
                request.Snapshot.ChargesEnabled,
                request.Snapshot.PayoutsEnabled,
                request.Snapshot.DetailsSubmitted,
                request.Snapshot.DisabledReason);

        if (!result.IsSuccess)
        {
            return Result.Failure(result.Error!);
        }

        await sellerAccountRepository.UpdateAsync(account, cancellationToken);
        return Result.Success();
    }
}
