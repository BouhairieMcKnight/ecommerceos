namespace ECommerceOS.PaymentService.Domain.Sellers;

/// <summary>
/// A seller's connected payout account (a Stripe Connect Express account).
/// The platform charges buyers and later transfers each seller's share to this account.
/// The aggregate id is the seller's <see cref="UserId"/>: one payout account per seller.
/// </summary>
public class SellerAccount : AggregateRoot<UserId>, IAuditableEntity
{
    [MaxLength(64)]
    public string ExternalAccountId { get; private set; } = string.Empty;

    [MaxLength(2)]
    public string Country { get; private set; } = string.Empty;

    public bool ChargesEnabled { get; private set; }
    public bool PayoutsEnabled { get; private set; }
    public bool DetailsSubmitted { get; private set; }
    public SellerAccountStatus Status { get; private set; }

    [MaxLength(256)]
    public string? DisabledReason { get; private set; }

    public DateTimeOffset CreatedOn { get; set; }
    public DateTimeOffset ModifiedOn { get; set; }

    /// <summary>Only an active account may receive transfers or appear in a checkout.</summary>
    public bool CanReceiveFunds => Status == SellerAccountStatus.Active;

    private SellerAccount()
    {
    }

    public static Result<SellerAccount> Create(UserId sellerId, string externalAccountId, string country)
    {
        if (string.IsNullOrWhiteSpace(externalAccountId))
        {
            return Result<SellerAccount>.Failure(SellerAccountErrors.InvalidExternalAccount);
        }

        if (string.IsNullOrWhiteSpace(country) || country.Length != 2)
        {
            return Result<SellerAccount>.Failure(SellerAccountErrors.InvalidCountry);
        }

        var account = new SellerAccount
        {
            Id = sellerId,
            ExternalAccountId = externalAccountId,
            Country = country.ToUpperInvariant(),
            Status = SellerAccountStatus.Onboarding
        };

        account.AddDomainEvent(new SellerAccountCreatedDomainEvent
        {
            SellerId = sellerId,
            ExternalAccountId = externalAccountId,
            OccurredOn = DateTimeOffset.UtcNow
        });

        return Result<SellerAccount>.Success(account);
    }

    /// <summary>
    /// Applies the capability snapshot reported by the payment provider (e.g. Stripe's account.updated webhook).
    /// The snapshot is absolute, so applying the same one twice is harmless.
    /// </summary>
    public Result<SellerAccount> UpdateCapabilities(
        bool chargesEnabled,
        bool payoutsEnabled,
        bool detailsSubmitted,
        string? disabledReason)
    {
        ChargesEnabled = chargesEnabled;
        PayoutsEnabled = payoutsEnabled;
        DetailsSubmitted = detailsSubmitted;
        DisabledReason = string.IsNullOrWhiteSpace(disabledReason) ? null : disabledReason;

        var previous = Status;
        if (Status != SellerAccountStatus.Disabled)
        {
            Status = chargesEnabled && payoutsEnabled && DisabledReason is null
                ? SellerAccountStatus.Active
                : !detailsSubmitted
                    ? SellerAccountStatus.Onboarding
                    : SellerAccountStatus.Restricted;
        }

        if (previous != Status)
        {
            AddDomainEvent(new SellerAccountStatusChangedDomainEvent
            {
                SellerId = Id,
                PreviousStatus = previous,
                Status = Status,
                OccurredOn = DateTimeOffset.UtcNow
            });
        }

        return Result<SellerAccount>.Success(this);
    }

    public Result<SellerAccount> Deauthorize()
    {
        ChargesEnabled = false;
        PayoutsEnabled = false;
        var previous = Status;
        Status = SellerAccountStatus.Disabled;
        DisabledReason = "account.application.deauthorized";

        if (previous != Status)
        {
            AddDomainEvent(new SellerAccountStatusChangedDomainEvent
            {
                SellerId = Id,
                PreviousStatus = previous,
                Status = Status,
                OccurredOn = DateTimeOffset.UtcNow
            });
        }

        return Result<SellerAccount>.Success(this);
    }
}

public enum SellerAccountStatus
{
    /// <summary>Account exists but the seller has not finished onboarding.</summary>
    Onboarding,
    /// <summary>Onboarding done, but the provider is requiring more information or has paused capabilities.</summary>
    Restricted,
    /// <summary>Can receive transfers and payouts.</summary>
    Active,
    /// <summary>The seller disconnected the account from the platform.</summary>
    Disabled
}

public static class SellerAccountErrors
{
    public static readonly Error NotFound = Error.NotFound("SellerAccount.NotFound", "Seller payout account not found");

    public static readonly Error InvalidExternalAccount =
        Error.Validation("SellerAccount.ExternalAccount", "External payout account id is required");

    public static readonly Error InvalidCountry =
        Error.Validation("SellerAccount.Country", "Country must be a two-letter ISO code");

    public static readonly Error AlreadyActive =
        Error.Conflict("SellerAccount.AlreadyActive", "Seller payout account is already active");

    public static Error CannotReceiveFunds(UserId sellerId) => Error.Validation(
        "SellerAccount.CannotReceiveFunds",
        $"Seller {sellerId} has not completed payout onboarding and cannot sell yet");
}

public record SellerAccountCreatedDomainEvent : IDomainEvent
{
    public string Type => nameof(SellerAccount);
    public required UserId SellerId { get; init; }
    public required string ExternalAccountId { get; init; }
    public DateTimeOffset OccurredOn { get; init; }
}

public record SellerAccountStatusChangedDomainEvent : IDomainEvent
{
    public string Type => nameof(SellerAccount);
    public required UserId SellerId { get; init; }
    public SellerAccountStatus PreviousStatus { get; init; }
    public SellerAccountStatus Status { get; init; }
    public DateTimeOffset OccurredOn { get; init; }
}
