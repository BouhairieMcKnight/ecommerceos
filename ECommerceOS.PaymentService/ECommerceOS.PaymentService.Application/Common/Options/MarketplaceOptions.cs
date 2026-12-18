namespace ECommerceOS.PaymentService.Application.Common.Options;

/// <summary>Bound from the "Marketplace" configuration section.</summary>
public sealed class MarketplaceOptions
{
    public const string SectionName = "Marketplace";

    /// <summary>Share of each seller's gross sale the platform keeps, in percent (0-100).</summary>
    public decimal PlatformFeePercent { get; set; } = 10m;

    /// <summary>Country used for new seller accounts when the seller does not give one (ISO 3166-1 alpha-2).</summary>
    public string DefaultSellerCountry { get; set; } = "US";

    /// <summary>Where Stripe sends the seller after finishing onboarding.</summary>
    public string OnboardingReturnUrl { get; set; } = "https://localhost:8001/seller/onboarding/complete";

    /// <summary>Where Stripe sends the seller when an onboarding link has expired, to fetch a new one.</summary>
    public string OnboardingRefreshUrl { get; set; } = "https://localhost:8001/seller/onboarding/refresh";

    /// <summary>How many transactions the settlement retry job processes per run.</summary>
    public int SettlementBatchSize { get; set; } = 50;
}
