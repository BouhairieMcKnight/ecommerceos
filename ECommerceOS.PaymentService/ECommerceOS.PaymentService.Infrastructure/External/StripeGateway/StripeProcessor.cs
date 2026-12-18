using ECommerceOS.PaymentService.Application.Sellers.Command.SyncSellerAccount;
using ECommerceOS.PaymentService.Application.Transactions.Command.CreateTransaction;
using ECommerceOS.PaymentService.Application.Transactions.Command.Disputes;
using ECommerceOS.PaymentService.Application.Transactions.Command.FailTransaction;
using ECommerceOS.PaymentService.Application.Transactions.Command.RecordExternalRefund;
using ECommerceOS.PaymentService.Application.Transactions.Command.SettleTransaction;
using ECommerceOS.PaymentService.Infrastructure.StateMachines;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using ECommerceOS.Shared.DTOs;
using MassTransit;
using Address = ECommerceOS.Shared.ValueObjects.Address;
using Event = Stripe.Event;

namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

/// <summary>
/// Turns verified Stripe webhook events into application commands.
///
/// Buyer flow:  checkout.session.completed → transaction created (authorized, not captured)
///              payment_intent.amount_capturable_updated → checkout saga captures once the order is reserved
///              payment_intent.succeeded → transaction captured, order confirmed, sellers paid (minus platform fee)
///              payment_intent.payment_failed / canceled → transaction cancelled
/// After sale:  charge.refunded (dashboard refunds), charge.dispute.created / closed
/// Sellers:     account.updated, account.application.deauthorized (Connect webhook endpoint)
///
/// Handlers throw on transient failures so the endpoint answers 5xx and Stripe redelivers the event;
/// every command they send is idempotent.
/// </summary>
public class StripeProcessor(
    SessionService sessionService,
    ILogger<StripeProcessor> logger,
    PaymentIntentService paymentIntentService,
    RefundService refundService,
    StripePaymentService stripePaymentService,
    PaymentDbContext dbContext,
    IPublishEndpoint publishEndpoint,
    IRequestClient<PaymentIntentCapturable> capturableClient,
    IMediator mediator)
{
    public async Task HandleStripeEventAsync(Event stripeEvent, CancellationToken cancellationToken = default)
    {
        await (stripeEvent.Type switch
        {
            EventTypes.SetupIntentSucceeded =>
                ProcessSetupIntentSucceededAsync(stripeEvent, cancellationToken),
            EventTypes.CheckoutSessionCompleted =>
                ProcessCheckoutCompletedAsync(stripeEvent, cancellationToken),
            EventTypes.CheckoutSessionExpired =>
                ProcessCheckoutExpiredAsync(stripeEvent),
            EventTypes.PaymentIntentAmountCapturableUpdated =>
                ProcessPaymentCapturableAsync(stripeEvent, cancellationToken),
            EventTypes.PaymentIntentSucceeded =>
                ProcessPaymentCapturedAsync(stripeEvent, cancellationToken),
            EventTypes.PaymentIntentPaymentFailed or EventTypes.PaymentIntentCanceled =>
                ProcessPaymentFailedAsync(stripeEvent, cancellationToken),
            EventTypes.ChargeRefunded =>
                ProcessChargeRefundedAsync(stripeEvent, cancellationToken),
            EventTypes.ChargeDisputeCreated =>
                ProcessDisputeCreatedAsync(stripeEvent, cancellationToken),
            EventTypes.ChargeDisputeClosed =>
                ProcessDisputeClosedAsync(stripeEvent, cancellationToken),
            EventTypes.AccountUpdated =>
                ProcessAccountUpdatedAsync(stripeEvent, cancellationToken),
            EventTypes.AccountApplicationDeauthorized =>
                ProcessAccountDeauthorizedAsync(stripeEvent, cancellationToken),
            _ => Task.CompletedTask
        });
    }

    private async Task ProcessPaymentCapturableAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not PaymentIntent paymentIntent)
        {
            logger.LogWarning("Stripe payment intent payload was missing.");
            return;
        }

        if (!TryGetTransactionId(paymentIntent.Metadata, out var transactionId))
        {
            logger.LogWarning("Stripe payment intent capturable event missing TransactionId metadata.");
            return;
        }

        await RecordStripeIdsAsync(transactionId, paymentIntent.Id, paymentIntent.LatestChargeId, cancellationToken);

        // Waits until the checkout has stored it. If that fails this throws, and Stripe delivers the event again.
        await capturableClient.GetResponse<PaymentAuthorizationRecorded>(new PaymentIntentCapturable
        {
            TransactionId = transactionId,
            CapturableAmount = paymentIntent.AmountCapturable,
            Currency = paymentIntent.Currency
        }, cancellationToken);
    }

    /// <summary>The authorization was captured: record it, confirm the order and pay the sellers.</summary>
    private async Task ProcessPaymentCapturedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not PaymentIntent paymentIntent)
        {
            logger.LogWarning("Stripe payment intent payload was missing.");
            return;
        }

        if (!TryGetTransactionId(paymentIntent.Metadata, out var transactionId))
        {
            logger.LogWarning("Stripe payment intent success event missing TransactionId metadata.");
            return;
        }

        await RecordStripeIdsAsync(transactionId, paymentIntent.Id, paymentIntent.LatestChargeId, cancellationToken);

        var result = await mediator.Send(
            new SettleTransactionCommand(transactionId, paymentIntent.AmountReceived), cancellationToken);

        if (result.IsSuccess)
        {
            return;
        }

        if (result.Error?.Type == ErrorType.NotFound)
        {
            // The transaction row may not exist yet if events arrived out of order: let Stripe redeliver.
            throw new InvalidOperationException(
                $"Settling transaction {transactionId} failed: {result.Error?.Description}");
        }

        logger.LogError("Captured payment {PaymentIntentId} could not be settled for transaction {TransactionId}: {Reason}",
            paymentIntent.Id, transactionId, result.Error?.Description);
    }

    private async Task ProcessPaymentFailedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not PaymentIntent paymentIntent ||
            !TryGetTransactionId(paymentIntent.Metadata, out var transactionId))
        {
            return;
        }

        var reason = paymentIntent.LastPaymentError?.Message
                     ?? paymentIntent.CancellationReason
                     ?? stripeEvent.Type;

        var result = await mediator.Send(new FailTransactionCommand(transactionId, reason), cancellationToken);
        if (!result.IsSuccess && result.Error?.Type != ErrorType.NotFound)
        {
            logger.LogWarning("Could not cancel transaction {TransactionId}: {Reason}",
                transactionId, result.Error?.Description);
        }
    }

    /// <summary>Records refunds made outside this service, such as from the Stripe dashboard.</summary>
    private async Task ProcessChargeRefundedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not Charge charge)
        {
            return;
        }

        var transactionId = await ResolveTransactionIdAsync(charge.PaymentIntentId, charge.Id, cancellationToken);
        if (transactionId is null)
        {
            logger.LogWarning("Refunded charge {ChargeId} does not belong to a known transaction.", charge.Id);
            return;
        }

        var refunds = await refundService.ListAsync(
            new RefundListOptions { Charge = charge.Id, Limit = 100 },
            cancellationToken: cancellationToken);

        foreach (var refund in refunds.Data.Where(r => r.Status is "succeeded" or "pending"))
        {
            if (refund.Metadata?.GetValueOrDefault(StripeMetadataKeys.Source) == StripeMetadataKeys.SourcePlatform)
            {
                continue; // Recorded by RefundTransactionCommand.
            }

            var result = await mediator.Send(
                new RecordExternalRefundCommand(transactionId, refund.Id, refund.Amount, refund.Reason ?? "dashboard_refund"),
                cancellationToken);

            if (!result.IsSuccess)
            {
                throw new InvalidOperationException(
                    $"Recording refund {refund.Id} failed: {result.Error?.Description}");
            }
        }
    }

    private async Task ProcessDisputeCreatedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not Dispute dispute)
        {
            return;
        }

        var transactionId = await ResolveTransactionIdAsync(dispute.PaymentIntentId, dispute.ChargeId, cancellationToken);
        if (transactionId is null)
        {
            logger.LogWarning("Dispute {DisputeId} does not belong to a known transaction.", dispute.Id);
            return;
        }

        var result = await mediator.Send(new OpenDisputeCommand(transactionId, dispute.Id, dispute.Amount), cancellationToken);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"Opening dispute {dispute.Id} failed: {result.Error?.Description}");
        }

        logger.LogWarning("Dispute {DisputeId} opened on transaction {TransactionId} for {Amount}: {Reason}",
            dispute.Id, transactionId, dispute.Amount, dispute.Reason);
    }

    private async Task ProcessDisputeClosedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not Dispute dispute)
        {
            return;
        }

        var transactionId = await ResolveTransactionIdAsync(dispute.PaymentIntentId, dispute.ChargeId, cancellationToken);
        if (transactionId is null)
        {
            return;
        }

        // "won" and "warning_closed" (an inquiry that never became a chargeback) keep the funds.
        var won = dispute.Status != "lost";
        var result = await mediator.Send(new CloseDisputeCommand(transactionId, dispute.Id, won), cancellationToken);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"Closing dispute {dispute.Id} failed: {result.Error?.Description}");
        }
    }

    private async Task ProcessAccountUpdatedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not Account account)
        {
            return;
        }

        var result = await mediator.Send(
            new SyncSellerAccountCommand(StripePayoutGateway.ToSnapshot(account)), cancellationToken);

        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"Syncing account {account.Id} failed: {result.Error?.Description}");
        }
    }

    private async Task ProcessAccountDeauthorizedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stripeEvent.Account))
        {
            return;
        }

        await mediator.Send(
            new SyncSellerAccountCommand(
                new SellerAccountSnapshot(stripeEvent.Account, false, false, true, "deauthorized"),
                Deauthorized: true),
            cancellationToken);
    }

    /// <summary>A card saved through a SetupIntent becomes a reusable payment method for the buyer.</summary>
    private async Task ProcessSetupIntentSucceededAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not SetupIntent setup)
        {
            logger.LogWarning("Stripe setup intent payload was missing.");
            return;
        }

        if (!TryGetUserId(setup.Metadata, out var userId))
        {
            logger.LogWarning("Stripe setup intent event missing UserId metadata.");
            return;
        }

        if (string.IsNullOrWhiteSpace(setup.PaymentMethodId))
        {
            return;
        }

        await stripePaymentService.SavePaymentMethodAsync(
            userId, setup.PaymentMethodId, setup.CustomerId, cancellationToken);
    }

    private Task ProcessCheckoutExpiredAsync(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is Session session)
        {
            // Nothing was authorized, so there is nothing to release.
            logger.LogInformation("Checkout session {SessionId} expired without payment.", session.Id);
        }

        return Task.CompletedTask;
    }

    private async Task ProcessCheckoutCompletedAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not Session checkout)
        {
            logger.LogWarning("Stripe checkout session payload was missing.");
            return;
        }

        var sessionOptions = new SessionGetOptions
        {
            Expand =
            [
                "line_items",
                "line_items.data.price.product",
                "payment_intent",
                "payment_intent.payment_method"
            ]
        };

        var session = await sessionService.GetAsync(checkout.Id, sessionOptions, cancellationToken: cancellationToken);
        var metadata = session.Metadata ?? new Dictionary<string, string>();

        if (!TryGetUserId(metadata, out var customerId))
        {
            logger.LogWarning("Stripe checkout session missing AccountId metadata.");
            return;
        }

        if (!TryGetTransactionId(metadata, out var transactionId))
        {
            logger.LogWarning("Stripe checkout session missing TransactionId metadata.");
            return;
        }

        if (await dbContext.Transactions.AsNoTracking().AnyAsync(t => t.Id == transactionId, cancellationToken))
        {
            return; // Redelivered event.
        }

        await RecordStripeIdsAsync(transactionId, session.PaymentIntentId, session.PaymentIntent?.LatestChargeId,
            cancellationToken);

        var paymentMethodNumber = session.PaymentIntent?.PaymentMethod?.Id;
        if (string.IsNullOrWhiteSpace(paymentMethodNumber))
        {
            var paymentIntentId = session.PaymentIntentId;
            if (!string.IsNullOrWhiteSpace(paymentIntentId))
            {
                var paymentIntent = await paymentIntentService.GetAsync(paymentIntentId, cancellationToken: cancellationToken);
                paymentMethodNumber = paymentIntent.PaymentMethodId;
            }
        }

        if (string.IsNullOrWhiteSpace(paymentMethodNumber))
        {
            logger.LogWarning("Stripe checkout session {SessionId} is missing payment method.", session.Id);
            return;
        }

        // A card typed in at checkout was never saved through a SetupIntent: register it now.
        var customerPaymentId = await stripePaymentService.SavePaymentMethodAsync(
            customerId, paymentMethodNumber, session.CustomerId, cancellationToken);

        var items = MapLineItems(session);
        if (items.Count == 0)
        {
            logger.LogWarning("Stripe checkout session {SessionId} had no mappable line items.", session.Id);
            return;
        }

        var shipping = session.CollectedInformation?.ShippingDetails?.Address ?? session.CustomerDetails?.Address;
        if (shipping is null)
        {
            logger.LogWarning("Stripe checkout session {SessionId} did not contain a shipping address.", session.Id);
            return;
        }

        var status = session.PaymentStatus switch
        {
            "paid" => nameof(TransactionStatus.Confirmed),
            "unpaid" => nameof(TransactionStatus.Pending),
            "no_payment_required" => nameof(TransactionStatus.Confirmed),
            _ => nameof(TransactionStatus.Pending)
        };

        var result = await mediator.Send(new CreateTransactionCommand
        {
            CustomerId = customerId,
            CustomerPaymentId = customerPaymentId,
            ShippingAddress = new Address(
                shipping.Line1 ?? string.Empty,
                shipping.City ?? string.Empty,
                shipping.State ?? string.Empty,
                shipping.Country ?? string.Empty,
                shipping.PostalCode ?? string.Empty),
            TransactionLineItems = items.Select(item => new TransactionLineItem
            {
                ProductId = item.ProductId,
                SellerId = item.SellerId,
                Cost = item.Cost,
                Quantity = item.Quantity
            }).ToList(),
            Status = status,
            TransactionId = transactionId
        }, cancellationToken);

        if (!result.IsSuccess)
        {
            var reason = result.Error?.Description ?? "Transaction could not be created";
            logger.LogWarning("Stripe checkout session {SessionId} failed: {Reason}", session.Id, reason);

            if (!string.IsNullOrWhiteSpace(session.PaymentIntentId))
            {
                await paymentIntentService.CancelAsync(session.PaymentIntentId, cancellationToken: cancellationToken);
            }

            var @event = new TransactionFailed
            {
                TransactionId = transactionId,
                CreatedAt = DateTime.UtcNow,
                CustomerId = customerId,
                Reason = reason,
            };

            // The checkout saga listens for TransactionFailed on the in-process bus.
            await publishEndpoint.Publish(@event, cancellationToken);
        }
    }

    /// <summary>Remembers which PaymentIntent and charge belong to a transaction, for captures, refunds and transfers.</summary>
    private async Task RecordStripeIdsAsync(
        TransactionId transactionId,
        string? paymentIntentId,
        string? chargeId,
        CancellationToken cancellationToken)
    {
        var metadata = await dbContext.Set<StripeTransactionMetadata>()
            .FirstOrDefaultAsync(t => t.TransactionId == transactionId, cancellationToken);

        if (metadata is null)
        {
            logger.LogWarning("No checkout session recorded for transaction {TransactionId}.", transactionId);
            return;
        }

        metadata.AttachPaymentIntent(paymentIntentId, chargeId);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<TransactionId?> ResolveTransactionIdAsync(
        string? paymentIntentId,
        string? chargeId,
        CancellationToken cancellationToken)
    {
        var metadata = await dbContext.Set<StripeTransactionMetadata>()
            .AsNoTracking()
            .Where(t => (paymentIntentId != null && t.PaymentIntentId == paymentIntentId) ||
                        (chargeId != null && t.ChargeId == chargeId))
            .Select(t => t.TransactionId)
            .FirstOrDefaultAsync(cancellationToken);

        if (metadata is not null || string.IsNullOrWhiteSpace(paymentIntentId))
        {
            return metadata;
        }

        var paymentIntent = await paymentIntentService.GetAsync(paymentIntentId, cancellationToken: cancellationToken);
        return TryGetTransactionId(paymentIntent.Metadata, out var transactionId) ? transactionId : null;
    }

    private static List<CheckoutDto> MapLineItems(Session session)
    {
        var items = new List<CheckoutDto>();

        if (session.LineItems is null)
        {
            return items;
        }

        foreach (var lineItem in session.LineItems)
        {
            var productMetadata = lineItem.Price?.Product?.Metadata;
            if (productMetadata is null)
            {
                continue;
            }

            if (!productMetadata.TryGetValue("ProductId", out var productIdValue) ||
                !Guid.TryParse(productIdValue, out var productId))
            {
                continue;
            }

            if (!productMetadata.TryGetValue("SellerId", out var sellerIdValue) ||
                !Guid.TryParse(sellerIdValue, out var sellerId))
            {
                continue;
            }

            // Line total in minor units: unit price × quantity.
            var price = Convert.ToDecimal(lineItem.AmountTotal);
            var currency = lineItem.Currency ?? "usd";
            var quantity = Convert.ToInt32(lineItem.Quantity);

            items.Add(new CheckoutDto
            {
                ProductId = new ProductId(productId),
                SellerId = new UserId(sellerId),
                Cost = Money.Create(currency, price)!,
                Description = lineItem.Description ?? string.Empty,
                Name = lineItem.Description ?? string.Empty,
                Quantity = quantity == 0 ? 1 : quantity,
                ImageUrl = lineItem.Price?.Product?.Images?.FirstOrDefault() ?? string.Empty
            });
        }

        return items;
    }

    private static bool TryGetUserId(
        Dictionary<string, string>? metadata,
        out UserId userId)
    {
        metadata ??= [];
        if (metadata.TryGetValue(StripeMetadataKeys.UserId, out var userIdValue) &&
            Guid.TryParse(userIdValue, out var parsed) ||
            metadata.TryGetValue(StripeMetadataKeys.AccountId, out var customerIdValue) &&
            Guid.TryParse(customerIdValue, out parsed))
        {
            userId = new UserId(parsed);
            return true;
        }

        userId = new UserId(Guid.Empty);
        return false;
    }

    private static bool TryGetTransactionId(
        Dictionary<string, string>? metadata,
        out TransactionId transactionId)
    {
        if (metadata is not null &&
            metadata.TryGetValue(StripeMetadataKeys.TransactionId, out var transactionIdValue) &&
            Guid.TryParse(transactionIdValue, out var transactionGuid))
        {
            transactionId = new TransactionId(transactionGuid);
            return true;
        }

        transactionId = new TransactionId(Guid.Empty);
        return false;
    }
}
