namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

/// <summary>
/// Verifies the Stripe signature, then dispatches the event.
/// Two endpoints can deliver here: the platform's own events (WebhookSecret) and, for Stripe Connect,
/// events from sellers' connected accounts (ConnectWebhookSecret).
/// Returns false only when the signature is invalid; processing failures throw so Stripe redelivers.
/// </summary>
public sealed class StripeWebhookService(
    IOptions<StripeSettings> stripeOptions,
    StripeProcessor stripeProcessor,
    ILogger<StripeWebhookService> logger) : IStripeWebhookService
{
    public async Task<bool> TryHandleAsync(
        string payload,
        string signature,
        CancellationToken cancellationToken = default)
    {
        var settings = stripeOptions.Value;
        var secrets = new[] { settings.WebhookSecret, settings.ConnectWebhookSecret }
            .Where(secret => !string.IsNullOrWhiteSpace(secret));

        Event? stripeEvent = null;
        foreach (var secret in secrets)
        {
            try
            {
                // Accept events rendered with a different API version than this SDK pins;
                // the fields read here are stable across versions.
                stripeEvent = EventUtility.ConstructEvent(payload, signature, secret, 300, throwOnApiVersionMismatch: false);
                break;
            }
            catch (StripeException)
            {
                // Try the next secret.
            }
        }

        if (stripeEvent is null)
        {
            logger.LogWarning("Rejected a Stripe webhook with an invalid signature.");
            return false;
        }

        logger.LogInformation("Processing Stripe event {EventId} ({EventType})", stripeEvent.Id, stripeEvent.Type);
        await stripeProcessor.HandleStripeEventAsync(stripeEvent, cancellationToken);
        return true;
    }
}
