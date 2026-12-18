using System.Collections.Concurrent;
using System.Reflection;
using Confluent.SchemaRegistry;
using ECommerceOS.CatalogService.Presentation.GrpcServices;
using ECommerceOS.PaymentService.Application.Common.Interfaces;
using ECommerceOS.PaymentService.Application.Transactions.Command.SettleTransaction;
using ECommerceOS.PaymentService.Domain.Transactions;
using ECommerceOS.ReservationService;
using ECommerceOS.Shared.DTOs;
using ECommerceOS.Shared.Result;
using ECommerceOS.Shared.ValueObjects;
using Grpc.Core;
using Grpc.Net.ClientFactory;
using MediatR;
using Metadata = Grpc.Core.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerceOS.Checkout.Tests;

/// <summary>What Stripe knows. It outlives a restart of the payment service.</summary>
public sealed class StripeAccount
{
    public ConcurrentDictionary<TransactionId, long> Captured { get; } = new();
    public ConcurrentDictionary<TransactionId, long> Refunded { get; } = new();
    public ConcurrentDictionary<TransactionId, bool> Voided { get; } = new();
    public bool DeclineCapture { get; set; }
    public bool RejectRefunds { get; set; }
    public ConcurrentDictionary<string, string> IdempotencyKeys { get; } = new();
}

/// <summary>Stands in for Stripe: one payment per transaction, and the webhook that follows a capture.</summary>
public sealed class FakeStripe(StripeAccount account, IServiceScopeFactory scopes) : ITransactionService
{
    public async Task CapturePaymentAsync(
        TransactionId transactionId, long amount, Guid idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (account.DeclineCapture || account.Voided.ContainsKey(transactionId))
        {
            throw new InvalidOperationException("Capture declined");
        }

        if (!account.IdempotencyKeys.TryAdd($"capture-{idempotencyKey}", "done"))
        {
            return; // Stripe answers a repeated key with the first result.
        }

        Assert.True(account.Captured.TryAdd(transactionId, amount), "Captured twice");

        // payment_intent.succeeded
        await using var scope = scopes.CreateAsyncScope();
        var settled = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new SettleTransactionCommand(transactionId, amount), cancellationToken);
        Assert.True(settled.IsSuccess, settled.Error?.Description);
    }

    public Task<Result<string>> CancelTransactionAsync(
        TransactionId transactionId, TransactionStatus status, CancellationToken cancellationToken = default)
    {
        Assert.False(account.Captured.ContainsKey(transactionId), "A captured payment must be refunded, not voided");
        account.Voided[transactionId] = true;
        return Task.FromResult(Result<string>.Success("canceled"));
    }

    public Task<Result<string>> RefundAsync(TransactionId transactionId, long amount, string idempotencyKey,
        string reason, CancellationToken cancellationToken = default)
    {
        if (account.RejectRefunds)
        {
            return Task.FromResult(Result<string>.Failure(Error.Failure("Stripe.Refund", "Stripe is down")));
        }

        if (account.IdempotencyKeys.TryAdd(idempotencyKey, $"re_{Guid.NewGuid():N}"))
        {
            account.Refunded.AddOrUpdate(transactionId, amount, (_, before) => before + amount);
        }

        return Task.FromResult(Result<string>.Success(account.IdempotencyKeys[idempotencyKey]));
    }

    public Task<string> CreateCheckoutAsync(UserId userId, IEnumerable<CheckoutDto> products,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<string> RefundCheckoutAsync(TransactionId transactionId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<string> GetTransactionStatusAsync(string sessionId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/// <summary>No seller is onboarded in these tests, so settlements stay pending and nothing is transferred.</summary>
public class UnusedProxy<T> : DispatchProxy where T : class
{
    public static T Create() => Create<T, UnusedProxy<T>>();

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        throw new NotSupportedException($"{typeof(T).Name}.{method?.Name} was not expected");
}

/// <summary>In-memory schema registry, so the services' real Avro serializers can run.</summary>
public class FakeSchemaRegistry : DispatchProxy
{
    private static readonly List<Schema> Schemas = [];

    public static ISchemaRegistryClient Create() => Create<ISchemaRegistryClient, FakeSchemaRegistry>();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_MaxCachedSchemas": return 1000;
            case "get_Config": return Array.Empty<KeyValuePair<string, string>>();
            case "Dispose": return null;
            case "GetAssociationsByResourceNameAsync": return Task.FromResult(new List<Association>());
            case "GetSchemaAsync":
                lock (Schemas) return Task.FromResult(Schemas[(int)args![0]! - 1]);
            case "GetSchemaBySubjectAndIdAsync":
                lock (Schemas) return Task.FromResult(Schemas[(int)args![1]! - 1]);
            case "GetLatestWithMetadataAsync": return Task.FromResult<RegisteredSchema>(null!);
        }

        var schema = args!.OfType<Schema>().FirstOrDefault()
                     ?? (args!.OfType<string>().ElementAtOrDefault(1) is { } avro ? new Schema(avro, SchemaType.Avro) : null);
        if (schema is null)
        {
            throw new NotSupportedException($"ISchemaRegistryClient.{method.Name}");
        }

        int id;
        lock (Schemas)
        {
            id = Schemas.FindIndex(s => s.SchemaString == schema.SchemaString) + 1;
            if (id == 0)
            {
                Schemas.Add(schema);
                id = Schemas.Count;
            }
        }

        return method.ReturnType == typeof(Task<int>)
            ? Task.FromResult(id)
            : Task.FromResult(new RegisteredSchema((string)args![0]!, 1, id, schema.SchemaString, SchemaType.Avro, []));
    }
}

/// <summary>Calls the catalog's gRPC service class directly instead of over the network.</summary>
public sealed class InProcessGrpcFactory(IServiceProvider catalog) : GrpcClientFactory
{
    public override TClient CreateClient<TClient>(string name) => (TClient)(object)new Client(catalog);

    private sealed class Client(IServiceProvider catalog) : Reserve.ReserveClient
    {
        public override AsyncUnaryCall<ReservationResponse> ReserveInventoryAsync(ReserveInventoryRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            new(CallAsync(request, cancellationToken), Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => [], () => { });

        private async Task<ReservationResponse> CallAsync(ReserveInventoryRequest request, CancellationToken ct)
        {
            await using var scope = catalog.CreateAsyncScope();
            return await new InventoryReserveService(scope.ServiceProvider.GetRequiredService<IMediator>())
                .ReserveInventory(request, new CallContext(ct));
        }
    }

    private sealed class CallContext(CancellationToken cancellationToken) : ServerCallContext
    {
        protected override CancellationToken CancellationTokenCore => cancellationToken;
        protected override string MethodCore => "ReserveInventory";
        protected override string HostCore => "test";
        protected override string PeerCore => "test";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
