# ECommerceOS.CatalogService

`ECommerceOS.CatalogService` owns catalog browsing and shopping-cart workflows. It handles products, categories, cart state, checkout handoff, media uploads, and the gRPC inventory-reservation surface used by other services.

## Solution layout

- `ECommerceOS.CatalogService.Application` contains product, category, and cart use cases
- `ECommerceOS.CatalogService.Domain` contains catalog aggregates and domain rules
- `ECommerceOS.CatalogService.Domain.Tests` contains domain-focused tests
- `ECommerceOS.CatalogService.Infrastructure` contains persistence, messaging, caching, blob storage, external clients, and background jobs
- `ECommerceOS.CatalogService.Presentation` contains HTTP groups, gRPC services, and exception handling
- `ECommerceOS.CatalogService.WebApi` is the service host

## HTTP and gRPC surface

HTTP route groups:

- `/products`
- `/categories`
- `/cart`

The HTTP surface includes:

- create product (Seller or Admin role)
- get product by id
- get paginated products
- upload product images (the product's seller, or an Admin)
- delete product
- get category hierarchy
- get cart
- add item to cart (price, name and seller come from the product, not the request)
- submit checkout

gRPC surface:

- `ReserveInventory` via the `Reserve` contract in `ECommerceOS.Shared/Contracts/ProtoBuf/Reserve.proto`

## Infrastructure dependencies

- PostgreSQL database: `catalogdb`
- Amazon S3 for product images (LocalStack locally, S3 + CloudFront on AWS)
- Kafka producer for `catalog-event`
- Kafka consumer for `order-event`: empties bought items from the cart when an order is confirmed, returns stock when one fails or is cancelled
- Schema Registry for Avro serialization
- Redis plus session state for cart workflows
- Quartz for scheduled outbox publishing
- gRPC client to `PaymentService` checkout flow
- Amazon Cognito access tokens for authentication

## Configuration

Development configuration lives in `ECommerceOS.CatalogService.WebApi/appsettings.Development.json`.

Key sections:

- `ConnectionStrings:catalogdb`
- `ConnectionStrings:kafka`
- `ConnectionStrings:schemaRegistry`
- `ConnectionStrings:cache`
- `Storage:S3`: `BucketName`, `KeyPrefix`, `PublicBaseUrl`, `ServiceUrl` and `ForcePathStyle` (LocalStack only), `CreateBucketIfMissing`, `UploadUrlExpiryMinutes`
- `Cognito`: `Authority`, `ClientId`

## Run locally

Preferred:

```bash
dotnet run --project ../ECommerceOS.AppHost
```

Standalone:

```bash
dotnet run --project ECommerceOS.CatalogService.WebApi
```

Standalone execution requires PostgreSQL, Kafka, Schema Registry, Redis, an S3 endpoint, and any downstream service dependencies to be available.

## Product images

Images are stored in S3 under `<KeyPrefix>/<productId>/<file>` and served from `Storage:S3:PublicBaseUrl` (CloudFront in AWS).

Creating a product returns presigned upload URLs so the client can upload straight to S3:

```json
{
  "productId": "…",
  "imageUploads": [
    { "fileName": "front.jpg", "uploadUrl": "https://…presigned…", "publicUrl": "https://cdn…/products/<id>/front.jpg" }
  ]
}
```

`PUT` each file's bytes to its `uploadUrl` within `UploadUrlExpiryMinutes` (default 10). The product already stores the `publicUrl`s.

`PUT /products/upload-images` uploads through the service instead. It takes an `X-Idempotency-Key` header and a multipart form with `productId`, the `files`, and one `imageNames` value per file. Only the product's seller or an Admin can use it. Sending a file name again replaces that image.

Links are stored in the `product_images` table. The product page returns all of them in the order they were added, and the product list returns the first one.

On AWS the service authenticates with its ECS task role; it needs no access keys.

## Test

```bash
dotnet test ECommerceOS.CatalogService.slnx
```
