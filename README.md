# ECommerceOS

ECommerceOS is a distributed eCommerce platform built with .NET 10, .NET Aspire, and a clean architecture split across independently deployable services. The repository uses Aspire to orchestrate local infrastructure, wire service discovery, and expose a gateway over the service mesh.

## What is in this repository

- `ECommerceOS.AppHost` provisions local infrastructure, starts the services, and exposes the gateway.
- `ECommerceOS.CatalogService` owns products, categories, carts, checkout handoff, image uploads, and inventory reservation.
- `ECommerceOS.OrderService` owns order queries plus order-event publication and inventory reservation orchestration.
- `ECommerceOS.PaymentService` owns payment initialization, transaction sessions, Stripe integration, webhook handling, and payment events. It also runs the marketplace on Stripe Connect: seller onboarding, per-seller payouts minus a platform fee, refunds, and disputes.
- `ECommerceOS.ServiceDefaults` centralizes health checks, service discovery, HTTP resilience, and OpenTelemetry.
- `ECommerceOS.Shared` contains shared contracts, DTOs, value objects, auth helpers, and protobuf definitions.
- `ECommerceOS.OcelotApi` is the API gateway.
- Amazon Cognito handles sign-up, login, email verification and roles; see [Sign-in and roles](#sign-in-and-roles).
- `deploy/` holds the AWS deployment: a CDK app (`deploy/cdk`) and the service Dockerfile (`deploy/docker`).

## Architecture summary

The solution follows a consistent service layout:

- `*.Application` contains use cases and request handling.
- `*.Domain` contains aggregates, entities, and domain rules.
- `*.Infrastructure` owns persistence, messaging, caching, background jobs, external integrations, and outbound clients.
- `*.Presentation` exposes HTTP or gRPC endpoints and exception handling.
- `*.WebApi` hosts the service and wires the layers together.
- `*.Tests` or `*.Domain.Tests` contain service-level tests.

Local orchestration is handled by Aspire:

- PostgreSQL hosts `catalogdb`, `orderdb`, and `paymentdb`.
- Redis is provisioned for distributed caching and backplane support.
- Kafka and Schema Registry back integration events.
- LocalStack provides S3 for catalog media, the same API the services use against Amazon S3.
- A Cognito emulator (`jagregory/cognito-local`) stands in for Amazon Cognito.
- The Ocelot gateway exposes a single endpoint.

## Service interactions

- `CatalogService` calls `PaymentService` through gRPC checkout contracts in `ECommerceOS.Shared/Contracts/ProtoBuf/Checkout.proto`.
- `OrderService` calls `CatalogService` through gRPC inventory reservation contracts in `ECommerceOS.Shared/Contracts/ProtoBuf/Reserve.proto`.
- Services publish and consume Kafka integration events on `catalog-event`, `payment-event`, and `order-event`.
- Quartz-driven background jobs are used for outbox publishing in multiple services.

## Result and outbox patterns

This codebase uses a railroad-style result pattern, more commonly called railway-oriented programming, to keep application flows explicit. It is paired with the outbox pattern so state changes and cross-service messages are connected without publishing directly from request handlers.

### Railroad-style result flow

The shared `ECommerceOS.Shared.Result` package provides:

- `Result` and `Result<T>` to represent either success or failure.
- `Error` to carry a code, description, and category such as validation, not found, conflict, or failure.
- `Bind` and `BindAsync` to move to the next step only when the current step succeeded.
- `Tap` and `TapAsync` to run side effects such as persistence without breaking the pipeline.
- `Match` to convert the final result into a response DTO or an API error.

Typical handler flow in this repository:

```mermaid
flowchart LR
    A[Load aggregate or create value] --> B{Result success?}
    B -- No --> F[Return Error]
    B -- Yes --> C[Run domain method via Bind]
    C --> D{Still success?}
    D -- No --> F
    D -- Yes --> E[Persist side effect via TapAsync]
    E --> G[Map with Match]
```

Examples in the codebase:

- `CatalogService` category commands chain aggregate creation or mutation with repository writes.
- `OrderService` confirm and cancel commands chain aggregate loading, domain transitions, and updates, then let the outbox pick up any emitted domain events.

That gives the handlers a consistent shape:

- Domain rules return `Result` instead of throwing for expected business failures.
- Handlers short-circuit automatically when a step fails.
- API endpoints only need to translate the final `Result` into HTTP output, usually through `ToProblemDetails()`.

### Outbox flow

The outbox pattern is implemented in `CatalogService`, `OrderService`, and `PaymentService`.

Each service follows the same structure:

- Aggregates inherit from `AggregateRoot<TId>` and collect `DomainEvents`.
- A save-changes interceptor reads those domain events before EF Core commits.
- The interceptor maps selected domain events into integration events and stores them in `outbox_messages`.
- A Quartz job named `OutBoxPublisher` runs every 10 seconds, reads due rows with `FOR UPDATE SKIP LOCKED`, publishes them to Kafka, and updates `processed_on`, `attempts`, `error` and `next_attempt_at`.
- A failed publish is retried with exponential backoff: 5 s doubling to a 15 min cap, with jitter, for up to 30 attempts (about 6 h). It is configured under `Outbox:Retry`; see the [service defaults guide](ECommerceOS.ServiceDefaults/README.md#backoff-and-retries).

```mermaid
sequenceDiagram
    participant API as HTTP/gRPC request
    participant Handler as Application handler
    participant Aggregate as Domain aggregate
    participant Db as EF Core + PostgreSQL
    participant Outbox as outbox_messages
    participant Job as Quartz OutBoxPublisher
    participant Kafka as Kafka topic

    API->>Handler: Execute command
    Handler->>Aggregate: Call domain method
    Aggregate-->>Handler: Result + domain event(s)
    Handler->>Db: Save aggregate
    Db->>Outbox: Save aggregate data and outbox row in same transaction
    Job->>Outbox: Poll unprocessed rows
    Job->>Kafka: Publish integration event
    Job->>Outbox: Mark processed / increment attempts
```

The important constraint is that the handler does not publish directly to Kafka. It only commits business state. The infrastructure layer converts committed domain events into durable outbox records and publishes them later. That removes the classic failure window where the database commit succeeds but the message publish fails.

### How both patterns work together

The two patterns are deliberately connected:

1. A handler uses the result pipeline to decide whether a business operation is valid.
2. On success, the aggregate records domain events such as order creation or confirmation.
3. During `SaveChanges`, the interceptor serializes the corresponding integration event into `outbox_messages`.
4. The background publisher sends the event to Kafka after the database transaction has already succeeded.

```mermaid
flowchart TD
    A[Command handler] --> B[Bind / Tap result pipeline]
    B --> C{Business success?}
    C -- No --> D[Return failure Result]
    C -- Yes --> E[Aggregate stores domain event]
    E --> F[EF interceptor writes outbox row]
    F --> G[Quartz publisher reads row]
    G --> H[Kafka integration event]
```

One concrete example is the order flow:

- `Order.Create(...)` returns `Result<Order>` and adds `OrderCreatedDomainEvent`.
- `SubmitOrderCommandHandler` keeps building the aggregate and persists it only while each step succeeds.
- `DispatchDomainEventsInterceptor` in `OrderService.Infrastructure` converts `OrderCreatedDomainEvent`, `OrderConfirmedDomainEvent`, and `OrderCancelDomainEvent` into integration events such as `OrderSubmitted`, `OrderConfirmed`, and `OrderCancelled`.
- `OutBoxPublisher` reads those rows and publishes the serialized event envelope to Kafka.

This separation keeps business logic synchronous and explicit, while messaging remains durable and retryable.

## Sign-in and roles

Apps sign users up and in by calling Amazon Cognito directly, then send the **access token** to the gateway as `Authorization: Bearer …`. ID tokens are rejected. The gateway and every service check the token against the user pool's public keys (`AddCognitoAuthentication` in `ECommerceOS.Shared`).

Roles are Cognito groups. No request can choose one:

| Role | How a user gets it |
|------|--------------------|
| Customer | Everyone with a confirmed account |
| `Seller` | `POST /api/payment/seller/onboard`. The role is in the token after the next refresh, and is needed to create products. |
| `Admin` | Staff add the user to the `Admin` group in AWS |

Locally, the emulator has a pool `local_ecommerceos` with the app client `ecommerceos-local`. It sends no email; the confirmation code is in the log of the `cognito` container:

```bash
cognito() { curl -s http://localhost:9229 -H 'Content-Type: application/x-amz-json-1.1' \
  -H "X-Amz-Target: AWSCognitoIdentityProviderService.$1" -d "$2"; }

cognito SignUp '{"ClientId":"ecommerceos-local","Username":"ann@example.com","Password":"Passw0rd!","UserAttributes":[{"Name":"email","Value":"ann@example.com"}]}'
cognito ConfirmSignUp '{"ClientId":"ecommerceos-local","Username":"ann@example.com","ConfirmationCode":"<code>"}'
cognito InitiateAuth '{"ClientId":"ecommerceos-local","AuthFlow":"USER_PASSWORD_AUTH","AuthParameters":{"USERNAME":"ann@example.com","PASSWORD":"Passw0rd!"}}'
```

The emulator does not check password rules, and its users are lost when it stops.

## Local development

### Prerequisites

- .NET 10 SDK
- Docker Desktop or another container runtime supported by .NET Aspire
- HTTPS development certificate trusted locally
- Optional test credentials for Stripe (with Connect enabled) if you want to exercise payments end to end

### Start the full platform

```bash
dotnet restore ECommerceOS.slnx
dotnet run --project ECommerceOS.AppHost
```

The AppHost is the recommended entrypoint because it provisions and wires the infrastructure automatically.

### Useful local endpoints

- Gateway: `https://localhost:8001`
- PgAdmin: `http://localhost:5050`
- LocalStack (S3): `http://localhost:4566`
- Cognito emulator: `http://localhost:9229`
- Aspire dashboard: assigned by the AppHost launch profile at runtime

### Run a single service

Each service can be started independently with its `*.WebApi` project, but you must provide the infrastructure it depends on yourself.

```bash
dotnet run --project ECommerceOS.CatalogService/ECommerceOS.CatalogService.WebApi
dotnet run --project ECommerceOS.OrderService/ECommerceOS.OrderService.WebApi
dotnet run --project ECommerceOS.PaymentService/ECommerceOS.PaymentService.WebApi
```

## Configuration

Development defaults live in each service's `appsettings.Development.json`. The main configuration groups used across the solution are:

- `ConnectionStrings` for PostgreSQL, Kafka, Schema Registry, and Redis
- `Storage:S3` in `CatalogService` for product images
- `Cognito`: `Authority` (the user pool's issuer URL) and `ClientId` in every service and the gateway; `UserPoolId` and `ServiceUrl` (emulator only) in `PaymentService`
- `StripeWebhookOptions` and `Marketplace` (platform fee and so on) in `PaymentService`

Prefer user secrets or environment variables for anything sensitive.

## Rate limiting and retries

- **Rate limiting.** The gateway limits every client IP. Each service adds a per-user limit and stricter policies on payment and upload endpoints. Cognito limits sign-up and login attempts itself. Over the limit, clients get `429` with a `Retry-After` header.
- **Repeated requests.** Endpoints that take an `X-Idempotency-Key` header do the work once per user and key. A repeat gets the first successful answer, a failed request can be sent again with the same key, and a repeat sent while the first is still running gets a 409. Use a new key for a new request: a used key returns its saved answer even if the body is different. Answers are kept for 7 days; a daily job (`IdempotencyCleanupJob`) deletes older ones, and their keys then count as new.
- **Retries.** Outbound calls retry with exponential backoff and jitter: HTTP clients (idempotent requests only), gRPC between services, the Stripe API (including 429), Kafka consumers, and the outbox publisher.

Limits, exemptions and settings are in the [service defaults guide](ECommerceOS.ServiceDefaults/README.md#rate-limiting).

## API and gateway notes

- Each service exposes its own HTTP endpoints directly in Development.
- OpenAPI is enabled in Development for every `*.WebApi` host.
- Gateway routes are defined in `ECommerceOS.OcelotApi/ocelot.json`.
- The Stripe webhook route is forwarded through the gateway at `/webhook`.

## Testing

Run every test. The checkout tests take an order through the catalog, order and payment services together. They need a PostgreSQL server: Docker by default, or your own through `CHECKOUT_TEST_POSTGRES` (a connection string; each test creates and drops its own databases):

```bash
dotnet test ECommerceOS.slnx
```

Run a single service test surface:

```bash
dotnet test ECommerceOS.CatalogService/ECommerceOS.CatalogService.slnx
dotnet test ECommerceOS.OrderService/ECommerceOS.OrderService.slnx
dotnet test ECommerceOS.PaymentService/ECommerceOS.PaymentService.slnx
```

## Database migrations

Each service owns its schema through EF Core migrations, applied when it starts. After changing a model, add a migration (needs `dotnet tool install --global dotnet-ef`) and read the generated code before committing it:

```bash
project=ECommerceOS.OrderService/ECommerceOS.OrderService.Infrastructure
dotnet ef migrations add DescribeTheChange --project $project --startup-project $project
```

Use the same command for the catalog and payment services with their own `*.Infrastructure` project. A test fails when a model has changes without a migration. In Development the databases are recreated at every start unless `Database:ResetOnStartup` is `false`.

## Continuous integration

`.github/workflows/ci.yml` builds the solution, runs all tests and synthesizes the AWS stack for every pull request and every push to `main`.

## Deploying to AWS

`deploy/cdk` deploys the platform to AWS. It uses:

- ECS Fargate for the services;
- RDS PostgreSQL, MSK (Kafka) and ElastiCache (Redis);
- an Application Load Balancer for the gateway;
- Cognito for sign-up and login, sending its email through SES;
- S3 + CloudFront for images, and Secrets Manager for secrets.

```bash
cd deploy/cdk
cdk deploy -c senderEmail=no-reply@your-domain.com
```

See the [deployment guide](deploy/README.md) for the follow-up steps: Stripe webhooks, secrets and SES.

## Project guides

- [AWS deployment guide](deploy/README.md)

- [AppHost guide](ECommerceOS.AppHost/README.md)
- [Catalog service guide](ECommerceOS.CatalogService/README.md)
- [Order service guide](ECommerceOS.OrderService/README.md)
- [Payment service guide](ECommerceOS.PaymentService/README.md)
- [Service defaults guide](ECommerceOS.ServiceDefaults/README.md)
- [Shared contracts guide](ECommerceOS.Shared/README.md)
