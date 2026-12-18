# ECommerceOS.AppHost

`ECommerceOS.AppHost` is the local orchestration entrypoint for the distributed system. It provisions infrastructure, starts every service, configures service discovery, and exposes the Ocelot gateway used during local development.

## Responsibilities

- Starts the three service hosts: catalog, order, and payment
- Provisions PostgreSQL databases for each bounded context
- Provisions Redis, Kafka, Kafka UI, Schema Registry, LocalStack (S3), and a Cognito emulator
- Creates the integration-event topics used by the services
- Exposes a single Ocelot gateway endpoint over the service mesh

## Provisioned resources

- Redis: `cache`
- Kafka broker plus Kafka UI
- Schema Registry
- PostgreSQL server with:
  - `catalogdb`
  - `orderdb`
  - `paymentdb`
- PgAdmin on host port `5050`
- LocalStack (`localstack/localstack:4.9`, S3 only) on `http://localhost:4566`. The catalog service gets an `ecommerceos-catalog-images` bucket through `Storage__S3__*` settings and the LocalStack test credentials.
- Cognito emulator (`cognito`) on `http://localhost:9229`, with a fixed user pool and app client defined in `CognitoEmulator.cs`. Confirmation codes appear in its log.

## Event topics

The AppHost creates these Kafka topics when the broker becomes ready:

- `catalog-event`
- `payment-event`
- `order-event`

## Gateway

The gateway is the `ECommerceOS.OcelotApi` project; its routes live in `ECommerceOS.OcelotApi/ocelot.json`:

- Order traffic under `/api/order/{**catch-all}`
- Catalog traffic under `/api/catalog/{**catch-all}`
- Payment traffic under `/api/payment/{**catch-all}`
- Stripe webhook forwarding through `/webhook`

The HTTPS gateway endpoint is bound to `https://localhost:8001`.

## Run locally

```bash
dotnet run --project ECommerceOS.AppHost
```

This is the preferred way to run the platform locally because it supplies connection strings and service references automatically.

## Notes

- The launch profile also starts the Aspire dashboard and resource service endpoints dynamically.
- Service-to-service dependencies are declared here, including the gRPC relationships between catalog/payment and order/catalog.
