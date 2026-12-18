using System.Collections.Concurrent;
using ECommerceOS.CatalogService.Application.Carts.Commands.AddCartItem;
using ECommerceOS.CatalogService.Application.Common.Interfaces;
using ECommerceOS.CatalogService.Domain.Carts;
using ECommerceOS.CatalogService.Domain.Products;
using ECommerceOS.CatalogService.Infrastructure.Consumers;
using ECommerceOS.CatalogService.Infrastructure.Inventory;
using ECommerceOS.CatalogService.Infrastructure.IServiceCollectionExtensions;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data.Repositories;
using ECommerceOS.OrderService.Application.Common.Interfaces;
using ECommerceOS.OrderService.Domain.Orders;
using ECommerceOS.OrderService.Infrastructure.Grpc;
using ECommerceOS.OrderService.Infrastructure.IServiceCollectionExtensions;
using ECommerceOS.OrderService.Infrastructure.Persistence;
using ECommerceOS.OrderService.Infrastructure.Persistence.Data.Repositories;
using ECommerceOS.PaymentService.Application.Common.Interfaces;
using ECommerceOS.PaymentService.Application.Transactions.Command.CreateTransaction;
using ECommerceOS.PaymentService.Domain.Transactions;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.PaymentService.Infrastructure.Persistence.Data.Repositories;
using ECommerceOS.PaymentService.Infrastructure.ServiceCollectionExtensions;
using ECommerceOS.PaymentService.Infrastructure.StateMachines;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging;
using IIdempotencyService = ECommerceOS.Shared.Idempotency.IIdempotencyService;
using ECommerceOS.Shared.Result;
using ECommerceOS.Shared.ValueObjects;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using MassTransit;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using CatalogIdempotency = ECommerceOS.CatalogService.Infrastructure.Idempotency.IdempotencyService;
using PaymentIdempotency = ECommerceOS.PaymentService.Infrastructure.Idempotency.IdempotencyService;

using OrderRecovery = ECommerceOS.OrderService.Infrastructure.Background.CheckoutRecoveryJob;
using PaymentRecovery = ECommerceOS.PaymentService.Infrastructure.Background.CheckoutRecoveryJob;

namespace ECommerceOS.Checkout.Tests;

/// <summary>
/// The catalog, order and payment services side by side, each with its own database, bus, handlers and saga.
/// A pump moves outbox rows between them the way Kafka does. Stripe is <see cref="FakeStripe"/>.
/// </summary>
public sealed class CheckoutWorld : IAsyncDisposable
{
    private CancellationTokenSource _stop = new();
    private string _catalogDb = "", _ordersDb = "", _paymentsDb = "";
    private Task _pump = Task.CompletedTask;

    public ServiceProvider Catalog { get; private set; } = null!;
    public ServiceProvider Orders { get; private set; } = null!;
    public ServiceProvider Payments { get; private set; } = null!;
    public StripeAccount Stripe { get; } = new();
    public FakeImageStorage Images { get; } = new();

    /// <summary>Messages of these types vanish, as when the process stops before it handles them.</summary>
    public LostMessages Lost { get; } = new();

    /// <summary>Deliver every event twice, as Kafka may.</summary>
    public bool DuplicateDelivery { get; init; }

    public ConcurrentBag<IIntegrationEvent> Events { get; } = [];

    /// <summary>Warnings and errors the services logged; shown when a wait times out.</summary>
    public ConcurrentQueue<string> Problems { get; } = [];

    public async Task StartAsync(string server)
    {
        var run = Guid.NewGuid().ToString("N")[..12];
        string Database(string name) =>
            new NpgsqlConnectionStringBuilder(server) { Database = $"checkout_{name}_{run}", MaxPoolSize = 10 }.ToString();

        (_catalogDb, _ordersDb, _paymentsDb) = (Database("catalog"), Database("orders"), Database("payments"));
        BuildServices();

        await InScope<CatalogDbContext>(Catalog, db => db.Database.EnsureCreatedAsync());
        await InScope<OrderDbContext>(Orders, db => db.Database.EnsureCreatedAsync());
        await InScope<PaymentDbContext>(Payments, db => db.Database.EnsureCreatedAsync());

        await RunAsync();
    }

    private void BuildServices()
    {
        Catalog = BuildCatalog(_catalogDb);
        Orders = BuildOrders(_ordersDb);
        Payments = BuildPayments(_paymentsDb);
    }

    private async Task RunAsync()
    {
        foreach (var service in new[] { Catalog, Orders, Payments })
        {
            await service.GetRequiredService<IBusControl>().StartAsync(TimeSpan.FromSeconds(20));
        }

        _pump = PumpAsync();
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync();
        try { await _pump; } catch { /* already reported by Eventually */ }

        foreach (var service in new[] { Payments, Orders, Catalog }.Where(s => s is not null))
        {
            await service.GetRequiredService<IBusControl>().StopAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>Stops every service and starts new ones on the same databases. Everything held in memory is gone.</summary>
    public async Task RestartAsync()
    {
        await StopAsync();
        await Payments.DisposeAsync();
        await Orders.DisposeAsync();
        await Catalog.DisposeAsync();

        Lost.Clear();
        _stop = new CancellationTokenSource();
        BuildServices();
        await RunAsync();
    }

    /// <summary>Runs the recovery jobs as if an hour or more had passed.</summary>
    public async Task RecoverAsync()
    {
        var later = DateTimeOffset.UtcNow.AddHours(2);
        await InScope<OrderRecovery>(Orders, job => job.ResumeDueAsync(later, CancellationToken.None));
        await InScope<PaymentRecovery>(Payments, job => job.ResumeDueAsync(later, CancellationToken.None));
    }

    private ServiceProvider BuildCatalog(string connection)
    {
        var services = Common();
        CatalogService.Application.DependencyInjection.AddApplication(services);
        services.AddAvroRegistrations();
        services.AddSingleton(FakeSchemaRegistry.Create());
        services.AddScoped<ISaveChangesInterceptor, CatalogService.Infrastructure.Persistence.Data.Interceptors.DispatchDomainEventsInterceptor>();
        AddDatabase<CatalogDbContext>(services, connection);
        services.AddScoped<ICatalogRepository, CatalogRepository>();
        services.AddScoped<ICartRepository, CartRepository>();
        services.AddScoped<ICartService, InventoryService>();
        services.AddScoped<IInventoryReservations, InventoryReservations>();
        services.AddScoped<IIdempotencyService, CatalogIdempotency>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddFusionCache();
        services.AddScoped<CatalogService.Application.Common.Interfaces.ICacheService, CatalogService.Infrastructure.Caching.CacheService>();
        services.AddSingleton<IBlobService>(Images);
        AddBus(services, x => x.AddConsumer<OrderOutcomeConsumer>(), (cfg, context) => cfg.ConfigureEndpoints(context));
        return services.BuildServiceProvider();
    }

    private ServiceProvider BuildOrders(string connection)
    {
        var services = Common();
        OrderService.Application.DependencyInjection.AddApplication(services);
        services.AddAvroRegistrationExtension();
        services.AddSingleton(FakeSchemaRegistry.Create());
        services.AddScoped<ISaveChangesInterceptor, OrderService.Infrastructure.Persistence.Data.Interceptors.DispatchDomainEventsInterceptor>();
        AddDatabase<OrderDbContext>(services, connection);
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddSingleton<Grpc.Net.ClientFactory.GrpcClientFactory>(new InProcessGrpcFactory(Catalog));
        services.AddScoped<InventoryReservationService>();
        services.AddScoped<OrderRecovery>();
        AddBus(services, x => MessagingExtension.AddCheckoutHandling(x), (cfg, context) => MessagingExtension.UseCheckoutBus(cfg, context));
        return services.BuildServiceProvider();
    }

    private ServiceProvider BuildPayments(string connection)
    {
        var services = Common();
        PaymentService.Application.DependencyInjection.AddApplication(services);
        services.AddAvroSerialization();
        services.AddSingleton(FakeSchemaRegistry.Create());
        services.AddScoped<ISaveChangesInterceptor, PaymentService.Infrastructure.Persistence.Data.Interceptors.DispatchDomainEventsInterceptor>();
        AddDatabase<PaymentDbContext>(services, connection);
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<ISellerAccountRepository, SellerAccountRepository>();
        services.AddScoped<IIdempotencyService, PaymentIdempotency>();
        services.AddSingleton(UnusedProxy<IPayoutGateway>.Create());
        services.AddSingleton(Stripe);
        services.AddSingleton<FakeStripe>();
        services.AddSingleton<ITransactionService>(sp => sp.GetRequiredService<FakeStripe>());
        services.AddScoped<PaymentRecovery>();
        AddBus(services, x => AddMessagingExtension.AddCheckoutHandling(x), (cfg, context) => AddMessagingExtension.UseCheckoutBus(cfg, context));
        return services.BuildServiceProvider();
    }

    private ServiceCollection Common()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning).AddProvider(new ProblemLog(Problems)));
        services.AddOptions();
        services.AddSingleton(Lost);
        services.AddSingleton(TimeProvider.System);
        return services;
    }

    private static void AddDatabase<T>(IServiceCollection services, string connection) where T : DbContext =>
        services.AddDbContext<T>((sp, options) => options
            // Aspire turns retries on in the services, and retries forbid plain transactions: keep it the same here.
            .UseNpgsql(connection, npgsql => npgsql.EnableRetryOnFailure())
            .AddInterceptors(sp.GetServices<ISaveChangesInterceptor>()));

    private void AddBus(IServiceCollection services, Action<IBusRegistrationConfigurator> configure,
        Action<IInMemoryBusFactoryConfigurator, IBusRegistrationContext> useBus) =>
        services.AddMassTransit(x =>
        {
            configure(x);
            x.UsingInMemory((context, cfg) =>
            {
                cfg.UseConsumeFilter(typeof(LoseMessages<>), context);
                useBus(cfg, context);
            });
        });

    private async Task PumpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            await ForwardAsync<OrderDbContext>(Orders, Payments, Catalog);
            await ForwardAsync<PaymentDbContext>(Payments, Orders);
            await Task.Delay(20);
        }
    }

    private async Task ForwardAsync<T>(ServiceProvider from, params ServiceProvider[] to) where T : DbContext
    {
        await using var scope = from.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<T>();
        var deserializer = scope.ServiceProvider.GetRequiredService<IAsyncDeserializer<IIntegrationEvent>>();

        foreach (var row in await db.Set<OutboxMessage>().Where(m => m.ProcessedOn == null).OrderBy(m => m.CreatedAt).ToListAsync())
        {
            var message = await deserializer.DeserializeAsync(row.IntegrationEvent, false, new SerializationContext());
            Events.Add(message);
            foreach (var target in to)
            {
                for (var i = 0; i < (DuplicateDelivery ? 2 : 1); i++)
                {
                    await target.GetRequiredService<IBus>().Publish(message, message.GetType());
                }
            }

            row.ProcessedOn = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
    }

    // ---- actions

    public async Task<Product> AddProductAsync(decimal cents, int stock)
    {
        var product = Product.Create(new UserId(Guid.NewGuid()), Money.Create("usd", cents)!,
            Sku.Create("SKU000000000001")!, "Lamp", "A lamp", stock).Value!;
        await InScope<ICatalogRepository>(Catalog, repository => repository.AddAsync(product));
        return product;
    }

    public async Task<Result<CartResponse>> AddToCartAsync(UserId buyer, ProductId product, int quantity, Guid? key = null)
    {
        await using var scope = Catalog.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(new AddCartItemCommand
        {
            UserId = buyer, ProductId = product, Quantity = quantity, ImageUrl = "", IdempotentCommandId = key ?? Guid.NewGuid()
        });
    }

    /// <summary>checkout.session.completed for whatever the catalog would charge for the buyer's cart.</summary>
    public async Task<(TransactionId Transaction, long Total)> PayAsync(UserId buyer, bool authorizedFirst = false)
    {
        await using var catalog = Catalog.CreateAsyncScope();
        var lines = (await catalog.ServiceProvider.GetRequiredService<ICartRepository>().GetCheckoutRequestAsync(buyer)).Value!;
        var transactionId = new TransactionId(Guid.NewGuid());
        var items = lines.Select(line => new TransactionLineItem
        {
            ProductId = new ProductId(Guid.Parse(line.ProductId)),
            SellerId = new UserId(Guid.Parse(line.SellerId)),
            Cost = Money.Create(line.Price.Currency, (decimal)line.Price.Amount * line.Quantity)!,
            Quantity = line.Quantity
        }).ToList();
        var total = items.Sum(item => (long)item.Cost.Amount);

        // As the webhook does: it only returns once the checkout has stored the authorization.
        Task Authorize() => Payments.GetRequiredService<IBus>()
            .Request<PaymentIntentCapturable, PaymentAuthorizationRecorded>(new PaymentIntentCapturable
            {
                TransactionId = transactionId, CapturableAmount = total, Currency = "usd"
            });

        if (authorizedFirst) await Authorize();
        await SendAsync(Payments, new CreateTransactionCommand
        {
            TransactionId = transactionId,
            CustomerId = buyer,
            CustomerPaymentId = new PaymentId(Guid.NewGuid()),
            ShippingAddress = new Address("1 Main", "Austin", "TX", "US", "78701"),
            Status = nameof(TransactionStatus.Pending),
            TransactionLineItems = items
        });
        if (!authorizedFirst)
        {
            await Eventually(async () => await OrderAsync(transactionId) is not null, "the order to be created");
            await Authorize();
        }

        return (transactionId, total);
    }

    public static async Task SendAsync(IServiceProvider service, IRequest<Result> command)
    {
        await using var scope = service.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(command);
        Assert.True(result.IsSuccess, result.Error?.Description);
    }

    // ---- observations

    public Task<Order?> OrderAsync(TransactionId transaction) => Read<OrderDbContext, Order?>(Orders, db =>
        db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.TransactionId == transaction));

    public Task<int> StockAsync(ProductId product) => Read<CatalogDbContext, int>(Catalog, db =>
        db.Products.Where(p => p.Id == product).Select(p => p.Quantity).SingleAsync());

    public Task<Cart?> CartAsync(UserId buyer) => Read<CatalogDbContext, Cart?>(Catalog, db =>
        db.Carts.AsNoTracking().FirstOrDefaultAsync(c => c.CustomerId == buyer));

    /// <summary>Saga states by service; each finished checkout leaves exactly one row.</summary>
    public async Task<(string Order, string Payment)> SagasAsync(TransactionId transaction)
    {
        var order = await Read<OrderDbContext, string?>(Orders, db => db.Set<OrderService.Infrastructure.StateMachines.OrderState>()
            .Where(s => s.TransactionId == transaction).Select(s => s.CurrentState).SingleOrDefaultAsync());
        var payment = await Read<PaymentDbContext, string?>(Payments, db => db.Set<CheckoutState>()
            .Where(s => s.CorrelationId == transaction.Value).Select(s => s.CurrentState).SingleOrDefaultAsync());
        return (order ?? "", payment ?? "");
    }

    /// <summary>True while either saga still expects an answer.</summary>
    public async Task<bool> IsWaitingAsync(TransactionId transaction) =>
        await Read<OrderDbContext, bool>(Orders, db => db.Set<OrderService.Infrastructure.StateMachines.OrderState>()
            .AnyAsync(s => s.TransactionId == transaction && s.NextAttemptAt != null)) ||
        await Read<PaymentDbContext, bool>(Payments, db => db.Set<CheckoutState>()
            .AnyAsync(s => s.CorrelationId == transaction.Value && s.NextAttemptAt != null));

    public Task<long> RecordedRefundAsync(TransactionId transaction) => Read<PaymentDbContext, long>(Payments, db =>
        db.Transactions.Where(t => t.Id == transaction).Select(t => t.AmountRefunded).SingleAsync());

    public static async Task InScope<T>(IServiceProvider service, Func<T, Task> action) where T : notnull
    {
        await using var scope = service.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    private static async Task<TResult> Read<T, TResult>(IServiceProvider service, Func<T, Task<TResult>> read) where T : notnull
    {
        await using var scope = service.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<T>());
    }

    public async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (_pump.IsFaulted) await _pump;
            Assert.True(DateTime.UtcNow < deadline,
                $"Timed out waiting for {what}. Events: {string.Join(", ", Events.Select(e => e.GetType().Name))}\n{string.Join("\n", Problems)}");
            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await InScope<CatalogDbContext>(Catalog, db => db.Database.EnsureDeletedAsync());
        await InScope<OrderDbContext>(Orders, db => db.Database.EnsureDeletedAsync());
        await InScope<PaymentDbContext>(Payments, db => db.Database.EnsureDeletedAsync());
        await Payments.DisposeAsync();
        await Orders.DisposeAsync();
        await Catalog.DisposeAsync();
    }
}

/// <summary>Returns links as S3 does, finishing the first file last so that order has to be kept on purpose.</summary>
public sealed class FakeImageStorage : IBlobService
{
    private int _delay = 200;
    private int _uploads;

    public bool IsDown { get; set; }
    public int Uploads => _uploads;

    public async Task<string> UploadImagesAsync(Stream stream, string folder, string fileName, CancellationToken cancellationToken = default)
    {
        if (IsDown) throw new IOException("Storage is down");
        Interlocked.Increment(ref _uploads);
        await Task.Delay(Math.Max(0, Interlocked.Add(ref _delay, -60)), cancellationToken);
        return Url(folder, fileName);
    }

    public Task<IReadOnlyList<ImageUploadTarget>> CreateUploadTargetsAsync(
        string folder, IEnumerable<string> fileNames, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ImageUploadTarget>>(
            fileNames.Select(name => new ImageUploadTarget(name, "https://upload/" + name, Url(folder, name))).ToList());

    private static string Url(string folder, string name) => $"https://cdn/{folder}/{name}";
}

internal sealed class ProblemLog(ConcurrentQueue<string> problems) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => problems.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
    public void Dispose() { }
}

public sealed class LostMessages
{
    private readonly ConcurrentDictionary<string, int> _types = new();

    public void Lose(string messageType) => _types[messageType] = 0;
    public int Count(string messageType) => _types.GetValueOrDefault(messageType);
    public void Clear() => _types.Clear();

    public bool TryLose(Type type)
    {
        if (!_types.ContainsKey(type.Name)) return false;
        _types.AddOrUpdate(type.Name, 1, (_, count) => count + 1);
        return true;
    }
}

public sealed class LoseMessages<T>(LostMessages lost) : IFilter<ConsumeContext<T>> where T : class
{
    public Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next) =>
        lost.TryLose(typeof(T)) ? Task.CompletedTask : next.Send(context);
    public void Probe(ProbeContext context) { }
}
