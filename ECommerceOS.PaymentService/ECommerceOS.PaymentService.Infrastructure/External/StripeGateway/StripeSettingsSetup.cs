namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

public sealed record StripeSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Signing secret of the Connect webhook endpoint (events from sellers' connected accounts).</summary>
    public string ConnectWebhookSecret { get; set; } = string.Empty;

    /// <summary>
    /// Retries Stripe.net makes for network errors, 409 conflicts and 5xx responses, with exponential backoff
    /// and jitter and one idempotency key for all attempts. 0 disables them.
    /// </summary>
    public int MaxNetworkRetries { get; set; } = 3;

    /// <summary>Retries for 429 (rate limited) responses, which Stripe.net does not retry itself.</summary>
    public int MaxRateLimitRetries { get; set; } = 3;
}

public sealed class StripeSettingsSetup(
    IConfiguration configuration) 
    : IConfigureOptions<StripeSettings>
{
    public void Configure(StripeSettings options)
    {
        configuration.GetSection("StripeWebhookOptions").Bind(options);
    }
}

public sealed class StripeClientOptionsSetup(IOptions<StripeSettings> stripeOptions)
    : IConfigureOptions<StripeClientOptions>
{
    public void Configure(StripeClientOptions options)
    {
        var stripeClientOptions = stripeOptions.Value;
        
        options.ApiKey = stripeClientOptions.ApiKey;
    }
}