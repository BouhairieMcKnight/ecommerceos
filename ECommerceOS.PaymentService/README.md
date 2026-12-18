# ECommerceOS.PaymentService

`ECommerceOS.PaymentService` owns payment orchestration and Stripe integration. It exposes payment, transaction and seller endpoints, processes payment-related events, serves checkout gRPC requests, and handles Stripe webhooks.

It runs a multi-seller marketplace on Stripe Connect: buyers pay the platform once, and each seller is paid their share minus a platform fee.

## Solution layout

- `ECommerceOS.PaymentService.Application` contains payment and transaction use cases
- `ECommerceOS.PaymentService.Domain` contains payment and transaction domain logic
- `ECommerceOS.PaymentService.Domain.Tests` contains domain tests
- `ECommerceOS.PaymentService.Infrastructure` contains persistence, messaging, Stripe integrations, caching, background jobs, and state machines
- `ECommerceOS.PaymentService.Presentation` contains HTTP groups, gRPC services, webhook endpoints, and exception handling
- `ECommerceOS.PaymentService.WebApi` is the service host

## HTTP and gRPC surface

HTTP route groups:

- `/payment`
- `/transaction`
- `/seller` (Seller or Admin role, except `/seller/onboard`, which any signed-in user can call)
- `/stripe`

The HTTP surface includes:

- initialize payment
- get payment by id
- cancel payment
- get transaction by id
- cancel transaction (before capture it voids the authorization; after capture it refunds the buyer)
- refund a transaction: `POST /transaction/{id}/refund`
- seller onboarding, account status, Stripe Express dashboard link, balance and settlements under `/seller`
- process Stripe webhook events

gRPC surface:

- `GetCheckoutSession` via the `Checkout` contract in `ECommerceOS.Shared/Contracts/ProtoBuf/Checkout.proto`. This is the only way to start a checkout: the catalog service sends its own prices, so a buyer cannot choose what they pay.

## Marketplace payments (Stripe Connect)

All amounts are in the currency's minor unit (cents).

### Seller onboarding

Sellers use Stripe Connect **Express** accounts.

| Endpoint | Purpose |
|----------|---------|
| `POST /seller/onboard` | Creates the seller's Express account (once), adds the user to the Cognito `Seller` group and returns a Stripe onboarding link. Body: `{ "email": "...", "country": "US" }`, both optional; the email defaults to the sign-in address. Refresh the token afterwards to get the role. |
| `GET /seller/account` | Onboarding status: `Onboarding`, `Restricted`, `Active` or `Disabled`. |
| `POST /seller/account/refresh` | Pulls the latest status from Stripe; webhooks normally keep it current. |
| `POST /seller/dashboard-link` | Single-use login link to the seller's Stripe Express dashboard (payouts, tax forms). |
| `GET /seller/balance` | The seller's Stripe balance (available and pending). |
| `GET /seller/settlements?pageNumber=1&pageSize=20` | Per-order earnings: gross, platform fee, net, refunded, and transfer status. |

Stripe sends `account.updated` webhooks and the service keeps each seller's status in sync. A seller counts as `Active` once Stripe enables both charges and payouts. Checkout fails if any seller in the cart is not `Active`.

### Money flow

1. **Checkout.** The buyer pays the platform through Stripe Embedded Checkout. The payment is authorized with manual capture, and every Stripe object carries the transaction id as its `transfer_group`.
2. **Capture.** After the order is confirmed, the checkout saga captures the payment. On `payment_intent.succeeded` the transaction is marked captured and `TransactionConfirmed` is published.
3. **Settlement.** One settlement is created per seller: `gross` is the sum of that seller's items; `fee = round(gross × PlatformFeePercent / 100)`; `net = gross − fee`. Each net amount goes to the seller's connected account as a Stripe Transfer, using the buyer's charge as `source_transaction`. Each transfer has an idempotency key, so retries never pay twice.
4. **Retries.** If a transfer fails, the settlement is marked `Failed`. Typical causes are a seller who isn't `Active` yet or a Stripe error. A Quartz job (`SettlementRetryJob`) retries every 5 minutes.

### Refunds

`POST /transaction/{id}/refund` takes the `X-Idempotency-Key` header and this body:

```json
{ "productIds": ["..."], "amount": 1500, "reason": "requested_by_customer" }
```

- Set `productIds` to refund those products, or `amount` for a partial refund spread across sellers in proportion to their share. Set neither to refund everything still refundable.
- **Customer:** may only refund their own transaction, and only in full.
- **Seller:** may refund only their own items.
- **Admin:** may refund anything.
- Each refund reverses the matching part of each seller's transfer: `seller reversal = refund × net / gross`. The platform fee is refunded in the same proportion.

Refunds made in the Stripe Dashboard arrive through `charge.refunded` and are recorded the same way.

### Disputes

`charge.dispute.created` marks the transaction `Disputed`. A lost dispute (`charge.dispute.closed` with status `lost`) is booked as a chargeback, and the sellers' transfers are reversed in proportion. A won dispute clears the flag.

### Stripe webhooks

The webhook endpoint (`/stripe/webhook-endpoint`, exposed at `/webhook` by the gateway) accepts events signed with either secret:

- `StripeWebhookOptions:WebhookSecret`, for platform account events: `checkout.session.completed`, `checkout.session.expired`, `setup_intent.succeeded`, `payment_intent.amount_capturable_updated`, `payment_intent.succeeded`, `payment_intent.payment_failed`, `payment_intent.canceled`, `charge.refunded`, `charge.dispute.created`, `charge.dispute.closed`.
- `StripeWebhookOptions:ConnectWebhookSecret`, for connected account events: `account.updated`, `account.application.deauthorized`.

To try this locally with the Stripe CLI:

```bash
stripe listen --skip-verify \
  --forward-to https://localhost:8001/webhook \
  --forward-connect-to https://localhost:8001/webhook
```

The CLI prints one signing secret (`whsec_…`) for the session. Set it as both `WebhookSecret` and `ConnectWebhookSecret` in user secrets.

## Infrastructure dependencies

- PostgreSQL database: `paymentdb`
- PostgreSQL table `checkout_sagas`: the progress of every payment. `CheckoutRecoveryJob` repeats captures, voids and refunds that got no answer, for about a day; after that it logs an error and leaves the row for manual handling
- Kafka producer for `payment-event`
- Kafka consumers for `order-event` and `catalog-event`
- Schema Registry for Avro serialization
- Redis-backed caching when provisioned by Aspire
- Quartz for scheduled outbox publishing and settlement retries
- Stripe client, webhook processing, and refund/session services
- Stripe Connect: accounts, account links, transfers, transfer reversals, balances
- Amazon Cognito: access tokens for authentication, and the admin API to read a buyer's email (for their Stripe customer) and to add sellers to their group

## Configuration

Development configuration lives in `ECommerceOS.PaymentService.WebApi/appsettings.Development.json`.

Key sections:

- `ConnectionStrings:paymentdb`
- `ConnectionStrings:kafka`
- `ConnectionStrings:schemaRegistry`
- `ConnectionStrings:cache`
- `Cognito`: `Authority`, `ClientId`, `UserPoolId`, `ServiceUrl` (emulator only)
- `StripeWebhookOptions`: `ApiKey`, `WebhookSecret`, `ConnectWebhookSecret`, `MaxNetworkRetries` (default `3`: network errors, 409, 5xx), `MaxRateLimitRetries` (default `3`: 429)
- `Marketplace`: `PlatformFeePercent` (default `10`), `DefaultSellerCountry` (`US`), `OnboardingReturnUrl`, `OnboardingRefreshUrl`, `SettlementBatchSize`

Keep the Stripe keys out of source control, for example:

```bash
dotnet user-secrets --project ECommerceOS.PaymentService.WebApi set "StripeWebhookOptions:ApiKey" "sk_test_..."
```

## Run locally

Preferred:

```bash
dotnet run --project ../ECommerceOS.AppHost
```

Standalone:

```bash
dotnet run --project ECommerceOS.PaymentService.WebApi
```

Standalone execution requires PostgreSQL, Kafka, Schema Registry, Redis if you want cache-backed behavior, plus valid Stripe settings for end-to-end payment flows.

## Test

```bash
dotnet test ECommerceOS.PaymentService.slnx
```
