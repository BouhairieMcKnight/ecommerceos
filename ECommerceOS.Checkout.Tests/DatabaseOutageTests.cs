using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using ECommerceOS.CatalogService.Application.Common.Interfaces;
using ECommerceOS.CatalogService.Domain.Products;
using ECommerceOS.CatalogService.Infrastructure.Inventory;
using ECommerceOS.CatalogService.Infrastructure.IServiceCollectionExtensions;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Order;
using ECommerceOS.Shared.Resilience;
using ECommerceOS.Shared.ValueObjects;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ECommerceOS.Checkout.Tests;

/// <summary>Kafka messages wait for an unreachable database or Schema Registry instead of being skipped. Uses a real broker, which needs Docker.</summary>
public sealed class DatabaseOutageTests(PostgresFixture postgres, KafkaFixture kafka)
    : IClassFixture<PostgresFixture>, IClassFixture<KafkaFixture>, IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _log = [];
    private readonly ISchemaRegistryClient _schemas = FakeSchemaRegistry.Create();
    private CuttableConnection _database = null!;
    private string _connection = "", _directConnection = "";

    public async Task InitializeAsync()
    {
        var server = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = $"outage_{Guid.NewGuid():N}" };
        _directConnection = server.ToString();
        _database = new CuttableConnection(server.Host!, server.Port);
        server.Host = "127.0.0.1";
        server.Port = _database.Port;
        server.Timeout = 5;
        _connection = server.ToString();

        await using var db = Direct();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        _database.Cut();
        await using var db = Direct();
        await db.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task CancelledOrders_AreRestockedAfterAnOutageAndARestart()
    {
        var (product, orders) = await AddOrdersAsync(3);

        // An outage that lasts longer than the retry limit.
        using (var first = await StartCatalogAsync())
        {
            await PublishCancelledAsync(orders[0]);
            await Eventually(async () => await StockAsync(product.Id) == 6, "the first order to be restocked");

            _database.Cut();
            await PublishCancelledAsync(orders[1]);
            await RetriesAsync(6);
            _database.Restore();
            await Eventually(async () => await StockAsync(product.Id) == 8, "the second order to be restocked");

            // The service stops while a message waits.
            _database.Cut();
            await PublishCancelledAsync(orders[2]);
            await RetriesAsync(3);
            await first.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
        }

        _database.Restore();
        Assert.Equal(8, await StockAsync(product.Id));
        using var second = await StartCatalogAsync();
        await Eventually(async () => await StockAsync(product.Id) == 10, "the third order to be restocked after the restart");
        await second.StopAsync();
    }

    [Fact]
    public async Task SchemaRegistryOutage_LosesNothing()
    {
        var (product, orders) = await AddOrdersAsync(2);
        var address = new Uri(await kafka.StartSchemaRegistryAsync());
        var registry = new CuttableConnection(address.Host, address.Port);
        using var direct = new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = address.ToString() });
        // A new client for every start of the service: schemas it already knows would hide the outage.
        ISchemaRegistryClient Client() => new CachedSchemaRegistryClient(
            new SchemaRegistryConfig { Url = $"http://127.0.0.1:{registry.Port}", RequestTimeoutMs = 5000 });
        Task WaitingAsync(int attempts) => Eventually(
            () => Task.FromResult(_log.Count(line => line.Contains("Schema Registry is unreachable")) >= attempts), "the message to wait");

        registry.Cut();
        using (var first = await StartCatalogAsync(Client()))
        {
            await PublishCancelledAsync(orders[0], direct);
            await PublishCancelledAsync(orders[1], direct);
            await WaitingAsync(4);
            await first.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
        }

        _log.Clear();
        using var second = await StartCatalogAsync(Client());
        await WaitingAsync(4);
        Assert.Equal(6, await StockAsync(product.Id));
        Assert.DoesNotContain(_log, line => line.Contains("R-FAULT"));

        registry.Restore();
        await Eventually(async () => await StockAsync(product.Id) == 10, "both orders to be restocked");
        await second.StopAsync();
        registry.Cut();
    }

    private async Task<(Product Product, OrderId[] Orders)> AddOrdersAsync(int count)
    {
        var product = Product.Create(new UserId(Guid.NewGuid()), Money.Create("usd", 1500m)!,
            Sku.Create("SKU000000000001")!, "Lamp", "A lamp", 10).Value!;
        var orders = Enumerable.Range(0, count).Select(_ => new OrderId(Guid.NewGuid())).ToArray();
        await using var db = Direct();
        db.Products.Add(product);
        await db.SaveChangesAsync();
        foreach (var order in orders)
        {
            Assert.True((await new InventoryReservations(db)
                .ReserveAsync(order, new Dictionary<ProductId, int> { [product.Id] = 2 })).IsSuccess);
        }

        return (product, orders);
    }

    [Fact]
    public async Task OutageLongerThanKafkasPollLimit_LosesNothing()
    {
        var topic = $"numbers-{Guid.NewGuid():N}";
        await kafka.CreateTopicAsync(topic);
        var seen = new ConcurrentDictionary<int, bool>();

        using var host = await StartAsync(services =>
        {
            services.AddSingleton(seen);
            services.ReleaseWaitingMessagesOnStop();
            services.AddMassTransit(bus =>
            {
                bus.UsingInMemory();
                bus.AddRider(rider =>
                {
                    rider.AddConsumer<NumberConsumer>();
                    rider.UsingKafka((context, cfg) =>
                    {
                        cfg.Host(kafka.Address);
                        cfg.TopicEndpoint<string, Number>(topic, topic, endpoint =>
                        {
                            endpoint.UseKafkaConsumerRetry(context);
                            endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                            // Polling stops when this many messages wait; by default after 1000, and Kafka allows 5 minutes.
                            endpoint.PrefetchCount = 1;
                            endpoint.SessionTimeout = TimeSpan.FromSeconds(6);
                            endpoint.MaxPollInterval = TimeSpan.FromSeconds(7);
                            endpoint.ConfigureConsumer<NumberConsumer>(context);
                        });
                    });
                });
            });
        });

        _database.Cut();
        using (var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = kafka.Address }).Build())
        {
            for (var i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(topic, new Message<string, string> { Key = "numbers", Value = $$"""{"value":{{i}}}""" });
            }
        }

        await Eventually(async () => await kafka.MembersAsync(topic) == 1, "the consumer to join");
        await Eventually(async () => await kafka.MembersAsync(topic) == 0, "Kafka to drop the consumer");
        Assert.Empty(seen);
        _database.Restore();

        await Eventually(() => Task.FromResult(seen.Count == 5), "every message to be handled");
        await host.StopAsync();
    }

    public sealed record Number(int Value);

    public sealed class NumberConsumer(CatalogDbContext db, ConcurrentDictionary<int, bool> seen) : IConsumer<Number>
    {
        public async Task Consume(ConsumeContext<Number> context)
        {
            await db.Products.CountAsync(context.CancellationToken);
            seen[context.Message.Value] = true;
        }
    }

    /// <summary>The catalog's own messaging set-up, on a database connection that can be cut.</summary>
    private async Task<IHost> StartCatalogAsync(ISchemaRegistryClient? schemas = null)
    {
        await kafka.CreateTopicAsync("order-event");
        return await StartAsync(services =>
        {
            services.AddSingleton(schemas ?? _schemas);
            services.AddScoped<IInventoryReservations, InventoryReservations>();
            services.AddMessaging();
        });
    }

    private async Task<IHost> StartAsync(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = kafka.Address });
        builder.Logging.AddProvider(new ProblemLog(_log));
        builder.Services.Configure<ConsumerRetryOptions>(retry =>
        {
            retry.RetryLimit = 2;
            retry.MinIntervalSeconds = retry.IntervalDeltaSeconds = 0.05;
            retry.OutageMaxIntervalSeconds = 0.3;
        });
        // As in the services, where EF Core's own retries wrap the driver's exception.
        builder.Services.AddDbContext<CatalogDbContext>(db => db.UseNpgsql(_connection,
            npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(50), null)));
        configure(builder.Services);
        builder.Services.PostConfigure<MassTransitHostOptions>(options =>
        {
            Assert.NotNull(options.ConsumerStopTimeout);
            options.ConsumerStopTimeout = TimeSpan.FromSeconds(1);
        });
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private async Task PublishCancelledAsync(OrderId order, ISchemaRegistryClient? schemas = null)
    {
        using var producer = new ProducerBuilder<string, OrderEvent>(new ProducerConfig { BootstrapServers = kafka.Address })
            .SetValueSerializer(new AvroSerializer<OrderEvent>(schemas ?? _schemas, new AvroSerializerConfig
            {
                AutoRegisterSchemas = true, SubjectNameStrategy = SubjectNameStrategy.Record
            }))
            .Build();
        await producer.ProduceAsync("order-event", new Message<string, OrderEvent>
        {
            Key = "order-event",
            Value = new OrderEvent
            {
                MessageId = Guid.NewGuid(), Type = nameof(OrderCancelled), CreatedAt = DateTime.UtcNow,
                IntegrationEvent = new OrderCancelled
                {
                    OrderId = order, TransactionId = new TransactionId(Guid.NewGuid()), CustomerId = new UserId(Guid.NewGuid()),
                    OrderItems = [], Reason = "test", CreatedAt = DateTime.UtcNow
                }
            }
        });
    }

    private CatalogDbContext Direct() =>
        new(new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(_directConnection).Options);

    private async Task<int> StockAsync(ProductId product)
    {
        await using var db = Direct();
        return await db.Products.Where(p => p.Id == product).Select(p => p.Quantity).SingleAsync();
    }

    /// <summary>Waits for more attempts. MassTransit logs only the first retry, EF Core every failed connection (two per attempt here).</summary>
    private async Task RetriesAsync(int count)
    {
        int Failures() => _log.Count(line => line.Contains("error occurred using the connection"));
        var target = Failures() + 2 * count;
        await Eventually(() => Task.FromResult(Failures() >= target), $"{count} retries");
        Assert.DoesNotContain(_log, line => line.Contains("R-FAULT"));
    }

    private async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.\n{string.Join("\n", _log.Where(l => l.Contains("R-") || l.Contains("onsumer")).TakeLast(8).Select(l => l[..Math.Min(l.Length, 600)]))}");
            await Task.Delay(50);
        }
    }
}

public sealed class WaitForDatabaseRetryPolicyTests
{
    private static readonly Exception Refused = new NpgsqlException("refused", new SocketException((int)SocketError.ConnectionRefused));

    [Fact]
    public void OnlyMissingDatabases_AreOutages()
    {
        Assert.True(IsOutage(Refused));
        Assert.True(IsOutage(new InvalidOperationException("wrapped by EF", Refused)));
        Assert.True(IsOutage(new NpgsqlException("dropped", new EndOfStreamException())));
        Assert.True(IsOutage(new NpgsqlException("no answer", new TimeoutException())));
        Assert.True(IsOutage(Answer("57P03"))); // Starting up.
        Assert.True(IsOutage(Answer("57P01"))); // Shutting down.

        Assert.False(IsOutage(Answer("23505"))); // Unique violation.
        Assert.False(IsOutage(new DbUpdateException("wrapped by EF", Answer("40P01")))); // Deadlock.
        Assert.False(IsOutage(new SocketException())); // Something else on the network.
        Assert.False(IsOutage(new TimeoutException()));
    }

    [Fact]
    public void OtherErrors_StillGiveUp_AndOutagesDoNotCount()
    {
        var filter = new PassThrough();
        IRetryPolicy policy = new WaitForDatabaseRetryPolicy(
            new MassTransit.RetryPolicies.ExponentialRetryPolicy(filter, 2, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero), TimeSpan.FromSeconds(30));
        using var context = policy.CreatePolicyContext(new TestContext());

        Assert.True(context.CanRetry(new InvalidOperationException(), out var attempt));
        for (var i = 0; i < 100; i++)
        {
            Assert.True(attempt.CanRetry(Refused, out attempt));
        }

        Assert.InRange(attempt.Delay!.Value.TotalSeconds, 20, 40);
        Assert.True(attempt.CanRetry(new InvalidOperationException(), out attempt));
        Assert.False(attempt.CanRetry(new InvalidOperationException(), out _));
    }

    private static bool IsOutage(Exception exception) => WaitForDatabaseRetryPolicy.IsDatabaseUnreachable(exception);
    private static PostgresException Answer(string state) => new("error", "ERROR", "ERROR", state);

    private sealed class TestContext() : MassTransit.Middleware.BasePipeContext(CancellationToken.None);

    private sealed class PassThrough : IExceptionFilter
    {
        public bool Match(Exception exception) => true;
        public void Probe(ProbeContext context) { }
    }
}

/// <summary>A Kafka broker in a container.</summary>
public sealed class KafkaFixture : IAsyncLifetime
{
    private readonly INetwork _network = new NetworkBuilder().Build();
    private IContainer _container = null!;
    private IContainer? _schemaRegistry;

    public string Address { get; private set; } = "";

    public async Task InitializeAsync()
    {
        // The broker has to announce the address clients use, so the port is chosen up front.
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Address = $"localhost:{port}";

        _container = new ContainerBuilder()
            .WithImage("confluentinc/confluent-local:8.1.1")
            .WithPortBinding(port, 9092)
            .WithNetwork(_network)
            .WithNetworkAliases("kafka")
            .WithEnvironment("KAFKA_LISTENERS", "PLAINTEXT://localhost:29092,CONTROLLER://localhost:29093,PLAINTEXT_HOST://0.0.0.0:9092,PLAINTEXT_INTERNAL://0.0.0.0:9093")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT,PLAINTEXT_HOST:PLAINTEXT,PLAINTEXT_INTERNAL:PLAINTEXT")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", $"PLAINTEXT://localhost:29092,PLAINTEXT_HOST://{Address},PLAINTEXT_INTERNAL://kafka:9093")
            .Build();
        await _container.StartAsync();

        using var admin = Admin();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (admin.GetMetadata(TimeSpan.FromSeconds(2)).Brokers.Count > 0) return;
            }
            catch (KafkaException) when (attempt < 30)
            {
                await Task.Delay(500);
            }
        }
    }

    public async Task CreateTopicAsync(string name)
    {
        using var admin = Admin();
        try
        {
            await admin.CreateTopicsAsync([new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1 }]);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
        {
        }
    }

    public async Task<int> MembersAsync(string group)
    {
        using var admin = Admin();
        return (await admin.DescribeConsumerGroupsAsync([group])).ConsumerGroupDescriptions.Single().Members.Count;
    }

    public async Task<string> StartSchemaRegistryAsync()
    {
        _schemaRegistry = new ContainerBuilder()
            .WithImage("confluentinc/cp-schema-registry:7.7.8")
            .WithPortBinding(8081, true)
            .WithNetwork(_network)
            .WithEnvironment("SCHEMA_REGISTRY_HOST_NAME", "schema-registry")
            .WithEnvironment("SCHEMA_REGISTRY_LISTENERS", "http://0.0.0.0:8081")
            .WithEnvironment("SCHEMA_REGISTRY_KAFKASTORE_BOOTSTRAP_SERVERS", "PLAINTEXT://kafka:9093")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(8081).ForPath("/subjects")))
            .Build();
        await _schemaRegistry.StartAsync(new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token);
        return $"http://127.0.0.1:{_schemaRegistry.GetMappedPublicPort(8081)}";
    }

    public async Task DisposeAsync()
    {
        if (_schemaRegistry is not null) await _schemaRegistry.DisposeAsync();
        await _container.DisposeAsync();
        await _network.DisposeAsync();
    }

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Address })
        .SetLogHandler((_, _) => { }).SetErrorHandler((_, _) => { }).Build();
}

/// <summary>Forwards a local port to the database. While cut, connections are dropped and refused.</summary>
internal sealed class CuttableConnection
{
    private readonly string _host;
    private readonly int _port;
    private readonly ConcurrentDictionary<TcpClient, bool> _open = new();
    private TcpListener? _listener;

    public int Port { get; private set; }

    public CuttableConnection(string host, int port)
    {
        (_host, _port) = (host, port);
        Restore();
    }

    public void Restore()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync(_listener);
    }

    public void Cut()
    {
        _listener?.Stop();
        _listener = null;
        foreach (var client in _open.Keys) client.Dispose();
        _open.Clear();
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true) _ = ForwardAsync(await listener.AcceptTcpClientAsync(), listener);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Cut.
        }
    }

    private async Task ForwardAsync(TcpClient client, TcpListener listener)
    {
        using var server = new TcpClient();
        _open[client] = true;
        _open[server] = true;
        try
        {
            if (listener != _listener) return;
            await server.ConnectAsync(_host, _port);
            var (near, far) = (client.GetStream(), server.GetStream());
            await Task.WhenAny(near.CopyToAsync(far), far.CopyToAsync(near));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Cut.
        }
        finally
        {
            client.Dispose();
            _open.TryRemove(client, out _);
            _open.TryRemove(server, out _);
        }
    }
}
