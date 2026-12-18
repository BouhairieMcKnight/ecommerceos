# Deploying ECommerceOS to AWS

`deploy/cdk` is an AWS CDK app (C#) that runs the whole platform on AWS. Each local Aspire resource maps to a managed AWS service:

| Local (Aspire)                     | AWS                                                                   |
|------------------------------------|-----------------------------------------------------------------------|
| PostgreSQL container               | Amazon RDS for PostgreSQL 16 (`catalogdb`, `orderdb`, `paymentdb` on one instance) |
| Kafka container                    | Amazon MSK, 2 brokers (plaintext inside the VPC, TLS available)       |
| Schema Registry container          | `confluentinc/cp-schema-registry` on Fargate, reached as `schemaregistry:8081` |
| Redis container                    | Amazon ElastiCache for Redis                                          |
| LocalStack S3                      | Amazon S3 bucket + CloudFront (Origin Access Control) for catalog images |
| Cognito emulator                   | Amazon Cognito user pool, sending its email through Amazon SES        |
| user secrets                       | AWS Secrets Manager, injected as container environment variables     |
| Aspire service discovery           | ECS Service Connect with the same names: `catalogservice`, `orderservice`, `paymentservice` |
| Gateway on `https://localhost:8001`| Application Load Balancer in front of the Ocelot gateway (2 tasks)    |

Every service runs on ECS Fargate (ARM64). Images are built from `deploy/docker/Dockerfile` by `cdk deploy` and pushed to the CDK bootstrap ECR repository.

## Prerequisites

- An AWS account and credentials for it (`aws configure` or SSO)
- Node.js and the CDK CLI: `npm install -g aws-cdk`
- .NET 10 SDK
- Docker running locally (it builds the service images)
- Once per account and region: `cdk bootstrap`
- The sender address verified in SES, in the same region. Cognito refuses an unverified address, so do this before the first deployment and click the link SES sends:
  `aws sesv2 create-email-identity --email-identity no-reply@your-domain.com`

## Deploy

```bash
cd deploy/cdk
cdk deploy -c senderEmail=no-reply@your-domain.com
```

Optional context values:

| Context              | Default | Purpose |
|----------------------|---------|---------|
| `senderEmail`        | —       | **Required.** Address that Cognito's confirmation and password-reset emails come from. It must already be verified in SES. |
| `environmentName`    | `prod`  | Suffix for the stack (`ECommerceOS-<name>`), service and secret names. |
| `certificateArn`     | none    | ACM certificate for HTTPS on the load balancer. Without it the load balancer serves HTTP only. |
| `publicUrl`          | load balancer URL | Public base URL, e.g. `https://shop.example.com`; used for Stripe onboarding return links. |
| `platformFeePercent` | `10`    | Marketplace commission kept from each seller's share. |

The stack outputs `UserPoolId` and `UserPoolClientId` (what apps need to sign users in), `PublicUrl`, `StripeWebhookUrl`, `AppSecretName`, `ImagesCdnUrl` and `ClusterName`.

## After the first deploy

1. **Fill in the secrets.** Open the `ecommerceos/<env>/app` secret in Secrets Manager. `JwtSecret`, `GoogleClientId` and `GoogleClientSecret` in it are no longer used. Set:
   - `StripeApiKey`: your Stripe secret key (`sk_live_…` or `sk_test_…`)
   - `StripeWebhookSecret` and `StripeConnectWebhookSecret` (see step 2)

   The services read the secret when a task starts. Restart them after editing:
   `aws ecs update-service --cluster <ClusterName> --service <name>-<env> --force-new-deployment`.
2. **Register the Stripe webhooks.** Register two endpoints in the Stripe Dashboard (Developers → Webhooks), both pointing at the `StripeWebhookUrl` output:
   - **Your account** events: `checkout.session.completed`, `checkout.session.expired`, `setup_intent.succeeded`, `payment_intent.amount_capturable_updated`, `payment_intent.succeeded`, `payment_intent.payment_failed`, `payment_intent.canceled`, `charge.refunded`, `charge.dispute.created`, `charge.dispute.closed`. Copy its signing secret into `StripeWebhookSecret`.
   - **Connected accounts** events: `account.updated`, `account.application.deauthorized`. Copy its signing secret into `StripeConnectWebhookSecret`.
3. **Enable Stripe Connect.** In the Stripe Dashboard, enable Connect with **Express** accounts. Seller onboarding (`POST /api/payment/seller/onboard`) depends on it.
4. **SES.** A new SES account is in the sandbox and can only email verified addresses. Request production access before going live.

5. **Admins.** Add a user to the `Admin` group; nothing in the app can do it:
   `aws cognito-idp admin-add-user-to-group --user-pool-id <UserPoolId> --group-name Admin --username <email>`

## Operating notes

- **Permissions.** Only the payment service calls Cognito's admin API. Its task role allows `AdminGetUser` and `AdminAddUserToGroup` on this user pool and nothing else.

- **Databases.** Each service applies its EF Core migrations on startup, and does not start if one fails. A database created before migrations were introduced is brought up to the first migration and keeps its data. See [Database migrations](../README.md#database-migrations) for adding one. Deployments stop the old task first, but a rollback runs the old code on the new schema, so prefer changes the previous version can live with (add first, remove in a later release). The development-only database reset (`Database:ResetOnStartup`) never runs in Production. In Development it is on by default and also wipes unfinished checkouts; set it to `false` to try a restart locally.
- **Scaling.** The three domain services run one task each. Each service has its own fixed Kafka consumer group and keeps its saga state in PostgreSQL, so a restart continues where it stopped. Running two tasks of one service has not been tested (both would run the jobs, for example), so deployments still stop the old task before starting the new one.
- **Consumer groups.** The groups are `catalog-service`, `order-service` and `payment-service`. The first start with a new group reads each topic from the beginning once. While the database or the Schema Registry is unreachable, events wait until it is back, also across restarts. An event that fails for another reason after the consumer retries (`Messaging:Retry`, about 35 s) is logged and skipped, and a restart does not bring it back. To read a topic again, stop the service and reset its group with `kafka-consumer-groups --reset-offsets`.
- **Gateway.** The gateway is stateless and runs two tasks with zero-downtime deploys.
- **Kafka topics.** Each service creates its topics at startup (`Kafka__CreateTopics=true`, replication factor 2).
- **Rate limits.** Limits are per task and in memory. The gateway's per-IP limits apply to each of its two tasks, so a client can reach about twice the configured rate. Services see the real client IP because the stack sets `ForwardedHeaders__TrustAllProxies=true`. The security groups make that safe: only the load balancer reaches the gateway, and only tasks in the cluster reach the services.
- **gRPC.** The catalog and payment services serve REST on port 8080 and gRPC (HTTP/2 cleartext) on port 8081. Service Connect exposes gRPC as `catalogservice-grpc:8081` and `paymentservice-grpc:8081`.
- **Logs.** Each service writes to CloudWatch Logs under `/ecommerceos/<env>/<service>`. ECS Exec is enabled for debugging: `aws ecs execute-command …`.
- **Data retention.** RDS has deletion protection, 7-day backups and a snapshot on stack deletion. The images bucket is retained.
- **Cost.** The baseline is one NAT gateway, two MSK `kafka.t3.small` brokers, a `db.t4g.small` RDS instance, a `cache.t4g.micro` Redis node, and six Fargate tasks. Expect roughly a few hundred USD per month before traffic.

## Build one image by hand

```bash
docker build -f deploy/docker/Dockerfile \
  --build-arg PROJECT=ECommerceOS.PaymentService/ECommerceOS.PaymentService.WebApi/ECommerceOS.PaymentService.WebApi.csproj \
  --build-arg ASSEMBLY=ECommerceOS.PaymentService.WebApi \
  -t ecommerceos/paymentservice .
```

## Check the stack without deploying

```bash
cd deploy/cdk
cdk synth -c senderEmail=no-reply@example.com
```
