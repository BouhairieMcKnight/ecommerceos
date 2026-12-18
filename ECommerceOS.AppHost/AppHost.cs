using Confluent.Kafka;
using Confluent.Kafka.Admin;
using ECommerceOS.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

// The services have no launch profile in git, and without one they would run as Production and skip
// appsettings.Development.json.
var environment = builder.Environment.EnvironmentName;

var cache = builder.AddRedis("cache");

var kafka = builder.AddKafka("kafka")
    .WithKafkaUI();

var schemaRegistry = builder.AddSchemaRegistry("schemaRegistry")
    .WithReference(kafka)
    .WaitFor(kafka);

builder.Eventing.Subscribe<ResourceReadyEvent>(kafka.Resource, async (e, ct) =>
{
    var connectionString = await kafka.Resource.ConnectionStringExpression.GetValueAsync(ct);

    var config = new AdminClientConfig
    {
        BootstrapServers = connectionString
    };
    
    using var client = new AdminClientBuilder(config).Build();
    try
    {
        await client.CreateTopicsAsync([
            new TopicSpecification { Name = "catalog-event", NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = "payment-event", NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = "order-event", NumPartitions = 1, ReplicationFactor = 1 }
        ]);
    }
    catch (CreateTopicsException ex)
    {
        Console.WriteLine(ex);
        throw;
    }
});

var postgres = builder.AddPostgres("postgres")
    .WithPgAdmin(pgAdmin =>
    {
        pgAdmin.WithHostPort(5050);
    });

// Local stand-in for Amazon S3 (catalog images). On AWS the bucket comes from the CDK stack in deploy/.
const string localAwsRegion = "us-east-1";
var localstack = builder.AddContainer("localstack", "localstack/localstack", "4.9")
    .WithHttpEndpoint(port: 4566, targetPort: 4566, name: "gateway")
    .WithEnvironment("SERVICES", "s3")
    .WithEnvironment("AWS_DEFAULT_REGION", localAwsRegion);
var localstackEndpoint = localstack.GetEndpoint("gateway");

var paymentDb = postgres.AddDatabase("paymentdb");
var catalogDb = postgres.AddDatabase("catalogdb");
var orderDb = postgres.AddDatabase("orderdb");

var cognito = builder.AddCognitoEmulator();

var paymentService = builder.AddProject<Projects.ECommerceOS_PaymentService_WebApi>("paymentservice")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", environment)
    .WithCognito(cognito)
    .WithHttpEndpoint()
    .WithReference(paymentDb)
    .WaitFor(paymentDb)
    .WithReference(schemaRegistry)
    .WaitFor(schemaRegistry)
    .WithReference(cache)
    .WaitFor(cache)
    .WithReference(kafka)
    .WaitFor(kafka);


var catalogService = builder.AddProject<Projects.ECommerceOS_CatalogService_WebApi>("catalogservice")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", environment)
    .WithCognito(cognito)
    .WithHttpEndpoint()
    .WithReference(catalogDb)
    .WaitFor(catalogDb)
    .WithReference(paymentService)
    .WaitFor(paymentService)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry)
    .WaitFor(schemaRegistry)
    .WaitFor(localstack)
    .WithEnvironment("Storage__S3__BucketName", "ecommerceos-catalog-images")
    .WithEnvironment("Storage__S3__ServiceUrl", localstackEndpoint)
    .WithEnvironment("Storage__S3__ForcePathStyle", "true")
    .WithEnvironment("Storage__S3__CreateBucketIfMissing", "true")
    .WithEnvironment("AWS_REGION", localAwsRegion)
    .WithEnvironment("AWS_ACCESS_KEY_ID", "test")
    .WithEnvironment("AWS_SECRET_ACCESS_KEY", "test")
    .WithReference(cache)
    .WaitFor(cache);

var orderService = builder.AddProject<Projects.ECommerceOS_OrderService_WebApi>("orderservice")
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", environment)
    .WithCognito(cognito)
    .WithHttpEndpoint()
    .WithReference(orderDb)
    .WaitFor(orderDb)
    .WithReference(cache)
    .WaitFor(cache)
    .WithReference(catalogService)
    .WaitFor(catalogService)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry)
    .WaitFor(schemaRegistry);

// No launch profile: it defines an "https" endpoint of its own, which clashes with port 8001 below.
var gateway = builder.AddProject<Projects.ECommerceOS_OcelotApi>("gateway", launchProfileName: null)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", environment)
    .WithCognito(cognito)
    .WithHttpsEndpoint(port: 8001)
    .WithReference(paymentService)
    .WaitFor(paymentService)
    .WithReference(catalogService)
    .WaitFor(catalogService)
    .WithReference(orderService)
    .WaitFor(orderService);

builder.Build().Run();
