using System.ComponentModel.DataAnnotations;

namespace ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Models;

/// <summary>
/// Links a transaction to its Stripe objects. Written when the Checkout Session is created
/// (before the <see cref="Transaction"/> aggregate exists) and completed by webhooks.
/// <see cref="TransactionMetadata.Id"/> is the Checkout Session id.
/// </summary>
public sealed class StripeTransactionMetadata : TransactionMetadata
{
    public const string TypeValue = "stripe";

    [MaxLength(50)] public string StripeCustomerId { get; private set; } = string.Empty;

    [MaxLength(64)] public string? PaymentIntentId { get; private set; }

    /// <summary>The captured charge: the source of seller transfers and the target of refunds.</summary>
    [MaxLength(64)] public string? ChargeId { get; private set; }

    private StripeTransactionMetadata()
    {
    }

    public static StripeTransactionMetadata Create(
        TransactionId transactionId,
        string checkoutSessionId,
        string stripeCustomerId)
    {
        return new StripeTransactionMetadata
        {
            Id = checkoutSessionId,
            TransactionId = transactionId,
            StripeCustomerId = stripeCustomerId,
            Type = TypeValue
        };
    }

    public void AttachPaymentIntent(string? paymentIntentId, string? chargeId)
    {
        if (!string.IsNullOrWhiteSpace(paymentIntentId))
        {
            PaymentIntentId = paymentIntentId;
        }

        if (!string.IsNullOrWhiteSpace(chargeId))
        {
            ChargeId = chargeId;
        }
    }
}
