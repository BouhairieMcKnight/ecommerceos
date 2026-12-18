namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

/// <summary>
/// Moves money to sellers through the payment provider's marketplace product (Stripe Connect).
/// Amounts are in the currency's minor unit (cents).
/// </summary>
public interface IPayoutGateway
{
    /// <summary>Creates the seller's connected account and returns its provider id.</summary>
    Task<Result<string>> CreateConnectedAccountAsync(
        UserId sellerId, string? email, string country, CancellationToken cancellationToken = default);

    /// <summary>Hosted onboarding (KYC + bank details) link. Links are single-use and short-lived.</summary>
    Task<Result<string>> CreateOnboardingLinkAsync(string externalAccountId, CancellationToken cancellationToken = default);

    /// <summary>One-time login link to the seller's hosted dashboard (payouts, balance, tax forms).</summary>
    Task<Result<string>> CreateDashboardLinkAsync(string externalAccountId, CancellationToken cancellationToken = default);

    Task<Result<SellerAccountSnapshot>> GetAccountAsync(string externalAccountId, CancellationToken cancellationToken = default);

    Task<Result<SellerBalance>> GetBalanceAsync(string externalAccountId, CancellationToken cancellationToken = default);

    /// <summary>Sends <see cref="SellerTransferRequest.Amount"/> from the platform to the seller, funded by the buyer's charge.</summary>
    Task<Result<string>> TransferAsync(SellerTransferRequest request, CancellationToken cancellationToken = default);

    /// <summary>Pulls <paramref name="amount"/> back from an earlier transfer. Returns the reversal id.</summary>
    Task<Result<string>> ReverseTransferAsync(
        string transferId, long amount, string idempotencyKey, CancellationToken cancellationToken = default);
}

public sealed record SellerTransferRequest(
    TransactionId TransactionId,
    UserId SellerId,
    string DestinationAccountId,
    long Amount,
    string Currency,
    string IdempotencyKey);

public sealed record SellerAccountSnapshot(
    string ExternalAccountId,
    bool ChargesEnabled,
    bool PayoutsEnabled,
    bool DetailsSubmitted,
    string? DisabledReason);

public sealed record SellerBalance(
    IReadOnlyList<SellerBalanceAmount> Available,
    IReadOnlyList<SellerBalanceAmount> Pending);

public sealed record SellerBalanceAmount(string Currency, long Amount);
