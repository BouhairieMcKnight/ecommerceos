using Error = ECommerceOS.Shared.Result.Error;
using ECommerceOS.PaymentService.Application.Common.Options;

namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

/// <summary>
/// Stripe Connect with Express accounts, using "separate charges and transfers":
/// the platform charges the buyer, then transfers each seller's share from that charge.
/// Express sellers are paid out by Stripe on their payout schedule.
/// </summary>
public sealed class StripePayoutGateway(
    AccountService accountService,
    AccountLinkService accountLinkService,
    AccountLoginLinkService loginLinkService,
    BalanceService balanceService,
    TransferService transferService,
    TransferReversalService transferReversalService,
    PaymentDbContext dbContext,
    IOptions<MarketplaceOptions> marketplaceOptions,
    ILogger<StripePayoutGateway> logger) : IPayoutGateway
{
    public async Task<Result<string>> CreateConnectedAccountAsync(
        UserId sellerId,
        string? email,
        string country,
        CancellationToken cancellationToken = default)
    {
        var options = new AccountCreateOptions
        {
            Type = "express",
            Country = country.ToUpperInvariant(),
            Email = string.IsNullOrWhiteSpace(email) ? null : email,
            Capabilities = new AccountCapabilitiesOptions
            {
                CardPayments = new AccountCapabilitiesCardPaymentsOptions { Requested = true },
                Transfers = new AccountCapabilitiesTransfersOptions { Requested = true }
            },
            Metadata = new Dictionary<string, string>
            {
                [StripeMetadataKeys.SellerId] = sellerId.Value.ToString("D")
            }
        };

        return await CallAsync(async () =>
        {
            // One Stripe account per seller even if the request is retried.
            var account = await accountService.CreateAsync(
                options,
                new RequestOptions { IdempotencyKey = $"seller-account-{sellerId.Value:N}" },
                cancellationToken);
            return account.Id;
        }, "Stripe.CreateAccount");
    }

    public Task<Result<string>> CreateOnboardingLinkAsync(
        string externalAccountId,
        CancellationToken cancellationToken = default)
    {
        var options = new AccountLinkCreateOptions
        {
            Account = externalAccountId,
            RefreshUrl = marketplaceOptions.Value.OnboardingRefreshUrl,
            ReturnUrl = marketplaceOptions.Value.OnboardingReturnUrl,
            Type = "account_onboarding",
            Collect = "eventually_due"
        };

        return CallAsync(async () =>
        {
            var link = await accountLinkService.CreateAsync(options, cancellationToken: cancellationToken);
            return link.Url;
        }, "Stripe.AccountLink");
    }

    public Task<Result<string>> CreateDashboardLinkAsync(
        string externalAccountId,
        CancellationToken cancellationToken = default)
    {
        return CallAsync(async () =>
        {
            var link = await loginLinkService.CreateAsync(externalAccountId, cancellationToken: cancellationToken);
            return link.Url;
        }, "Stripe.LoginLink");
    }

    public Task<Result<SellerAccountSnapshot>> GetAccountAsync(
        string externalAccountId,
        CancellationToken cancellationToken = default)
    {
        return CallAsync(async () =>
        {
            var account = await accountService.GetAsync(externalAccountId, cancellationToken: cancellationToken);
            return ToSnapshot(account);
        }, "Stripe.GetAccount");
    }

    public Task<Result<SellerBalance>> GetBalanceAsync(
        string externalAccountId,
        CancellationToken cancellationToken = default)
    {
        return CallAsync(async () =>
        {
            var balance = await balanceService.GetAsync(
                new RequestOptions { StripeAccount = externalAccountId },
                cancellationToken);

            return new SellerBalance(
                balance.Available.Select(a => new SellerBalanceAmount(a.Currency, a.Amount)).ToList(),
                balance.Pending.Select(a => new SellerBalanceAmount(a.Currency, a.Amount)).ToList());
        }, "Stripe.Balance");
    }

    public async Task<Result<string>> TransferAsync(
        SellerTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        var metadata = await dbContext.Set<StripeTransactionMetadata>()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TransactionId == request.TransactionId, cancellationToken);

        if (string.IsNullOrWhiteSpace(metadata?.ChargeId))
        {
            return Result<string>.Failure(Error.Failure(
                "Stripe.Transfer", $"No captured charge recorded for transaction {request.TransactionId}"));
        }

        var options = new TransferCreateOptions
        {
            Amount = request.Amount,
            Currency = request.Currency,
            Destination = request.DestinationAccountId,
            // Funds the transfer from this charge: it waits for the charge's funds to become available
            // instead of drawing on the platform balance.
            SourceTransaction = metadata.ChargeId,
            TransferGroup = request.TransactionId.Value.ToString("D"),
            Metadata = new Dictionary<string, string>
            {
                [StripeMetadataKeys.TransactionId] = request.TransactionId.Value.ToString("D"),
                [StripeMetadataKeys.SellerId] = request.SellerId.Value.ToString("D")
            }
        };

        return await CallAsync(async () =>
        {
            var transfer = await transferService.CreateAsync(
                options,
                new RequestOptions { IdempotencyKey = request.IdempotencyKey },
                cancellationToken);
            return transfer.Id;
        }, "Stripe.Transfer");
    }

    public Task<Result<string>> ReverseTransferAsync(
        string transferId,
        long amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        return CallAsync(async () =>
        {
            var reversal = await transferReversalService.CreateAsync(
                transferId,
                new TransferReversalCreateOptions { Amount = amount },
                new RequestOptions { IdempotencyKey = idempotencyKey },
                cancellationToken);
            return reversal.Id;
        }, "Stripe.TransferReversal");
    }

    internal static SellerAccountSnapshot ToSnapshot(Account account) => new(
        account.Id,
        account.ChargesEnabled,
        account.PayoutsEnabled,
        account.DetailsSubmitted,
        account.Requirements?.DisabledReason);

    private async Task<Result<T>> CallAsync<T>(Func<Task<T>> call, string errorCode)
    {
        try
        {
            return Result<T>.Success(await call());
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "{Operation} failed: {Code} {Message}", errorCode, ex.StripeError?.Code, ex.Message);
            return Result<T>.Failure(Error.Failure(errorCode, ex.StripeError?.Message ?? ex.Message));
        }
    }
}

/// <summary>Metadata keys this service writes on Stripe objects.</summary>
public static class StripeMetadataKeys
{
    public const string TransactionId = "TransactionId";
    public const string SellerId = "SellerId";
    public const string UserId = "UserId";
    public const string AccountId = "AccountId";

    /// <summary>Marks refunds created by this service, so the charge.refunded webhook does not record them twice.</summary>
    public const string Source = "Source";
    public const string SourcePlatform = "ecommerceos";
}
