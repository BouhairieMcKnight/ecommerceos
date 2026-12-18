# ECommerceOS.ServiceDefaults

`ECommerceOS.ServiceDefaults` holds the common Aspire service configuration shared by the service hosts and the gateway.

## What it provides

- OpenTelemetry logging, tracing and metrics, including the `Microsoft.AspNetCore.RateLimiting` meter
- ASP.NET Core and `HttpClient` instrumentation
- OTLP exporter wiring when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured
- Default health checks
- Service discovery
- HTTP resilience for every `HttpClient` (see [Backoff and retries](#backoff-and-retries))
- Request rate limiting (`AddServiceRateLimiting`, `AddGatewayRateLimiting`)
- Forwarded headers, so rate limits and logs see the real client IP behind the load balancer and gateway
- Binding for the shared retry settings `Outbox:Retry` and `Messaging:Retry`

## Default endpoints

Services that call `MapDefaultEndpoints()` expose:

- `/alive` in every environment (liveness; used by the load balancer)
- `/health` in Development only

## Rate limiting

Each service host calls `builder.AddServiceRateLimiting()`, then `app.UseForwardedHeaders()` first in the pipeline and `app.UseRateLimiter()` right after `UseAuthentication()`. The gateway calls `builder.AddGatewayRateLimiting()` and `app.UseRateLimiter()` before `UseOcelot()`.

A rejected request gets **429 Too Many Requests** with a `Retry-After` header (seconds) and a ProblemDetails body.

| Limit | Where | Partition | Default |
|-------|-------|-----------|---------|
| `Edge` | Gateway, every request | client IP | burst 200, then 50 per second |
| `Global` | Every service request | signed-in user, else client IP | burst 100, then 20 per second |
| `payments` policy | Checkout sessions, cart checkout, refunds, cancellations, adding payment methods, seller onboarding and dashboard links | user | 20 per minute |
| `uploads` policy | Product creation, image uploads | user | 30 per minute |

Policies are attached with `.RequireRateLimiting(RateLimitPolicies.Payments)`; the names live in `ECommerceOS.Shared.RateLimiting.RateLimitPolicies`. The per-minute policies are token buckets: the full allowance can be used at once and then refills evenly over the minute.

These are never limited:

- `/alive` and `/health`
- The Stripe webhook (`/stripe/webhook-endpoint`, and `/webhook` at the gateway). Stripe retries deliveries itself and every payload is signature-checked.
- Service-to-service gRPC calls (`Content-Type: application/grpc`)

Every value can be changed in configuration, for example:

```json
"RateLimiting": {
  "Enabled": true,
  "Global": { "TokenLimit": 100, "TokensPerPeriod": 20, "ReplenishmentPeriodSeconds": 1 },
  "Payments": { "PermitLimit": 20, "WindowSeconds": 60 }
}
```

Limits are kept in memory per process. With N instances, a client can reach N times the configured rate; the gateway runs two tasks on AWS. Use a shared store such as Redis if limits must be exact across instances.

### Client IPs

`AddForwardedHeaders` (called by `AddServiceDefaults`) reads `X-Forwarded-For` and `X-Forwarded-Proto` and trusts only the nearest proxy. By default it trusts only loopback proxies, which covers local development. On AWS the stack sets `ForwardedHeaders:TrustAllProxies=true`, because the load balancer and gateway have changing addresses. That is safe only because the security groups allow no other way in. Ocelot forwards the client IP to the services through an `X-Forwarded-For` header transform on every route in `ocelot.json`.

## Backoff and retries

| What | Policy | Settings |
|------|--------|----------|
| `HttpClient` (all) | Standard resilience handler: 3 retries with exponential backoff and jitter from 2 s, honouring `Retry-After`; circuit breaker; timeouts. **Only idempotent methods (GET, PUT, DELETE…) are retried.** | `HttpClientResilience` (`HttpStandardResilienceOptions`) |
| gRPC clients (catalog → payment, order → catalog) | `AddGrpcRetryPolicy()` (in Shared) replaces the HTTP handler. It retries `Unavailable` up to 4 attempts with exponential backoff (0.5 s doubling to 5 s, randomized), and only calls the server has not started answering. Calls without a deadline get 30 s for all attempts together. | `Grpc:Retry` |
| Stripe API | Stripe.net retries network errors, 409 and 5xx, with exponential backoff and jitter. A handler underneath retries 429 (backoff from 1 s, honouring `Retry-After`). Every attempt reuses one idempotency key. | `StripeWebhookOptions:MaxNetworkRetries` (3), `StripeWebhookOptions:MaxRateLimitRetries` (3) |
| Kafka and in-process consumers and sagas | MassTransit exponential retry: 5 retries over about 35 s. Saga events that don't apply in the current state, validation, argument and format errors are not retried. **Kafka messages do not give up while the database or the Schema Registry is unreachable:** they wait, trying again after 1 s, 2 s, 4 s and so on up to every 30 s, and continue when it is back. The messages behind them wait too. | `Messaging:Retry` |
| Outbox publishing | A failed message waits 5 s, 10 s, 20 s and so on, capped at 15 min (±20% jitter), and stops after 30 attempts (about 6 h). It then stays in `outbox_messages` with its last error; set `attempts = 0, next_attempt_at = NULL` to publish it again. | `Outbox:Retry` |

## Why it exists

Without this project, each service would need to duplicate the same resilience, rate-limiting, telemetry, health-check and discovery setup. Keeping it here makes the distributed-system defaults consistent across every host.
