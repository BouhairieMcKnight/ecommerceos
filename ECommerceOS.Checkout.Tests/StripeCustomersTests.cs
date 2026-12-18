using System.Net;
using ECommerceOS.PaymentService.Application.Common.Interfaces;
using ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;
using ECommerceOS.PaymentService.Infrastructure.Persistence;
using ECommerceOS.Shared.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Stripe;

namespace ECommerceOS.Checkout.Tests;

public sealed class StripeCustomersTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Customer_IsCreatedOnce_WithTheEmailFromCognito()
    {
        var connection = new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
        {
            Database = $"customers_{Guid.NewGuid():N}"
        }.ConnectionString;
        await using var db = new PaymentDbContext(
            new DbContextOptionsBuilder<PaymentDbContext>().UseNpgsql(connection).Options);
        await db.Database.EnsureCreatedAsync();
        try
        {
            var stripe = new RecordingStripe();
            var customers = new StripeCustomers(
                new CustomerService(new StripeClient("sk_test_x", httpClient: new SystemNetHttpClient(new HttpClient(stripe)))),
                db, new OneUser());
            var user = new UserId(Guid.NewGuid());

            Assert.Equal("cus_1", await customers.GetOrCreateAsync(user));
            Assert.Equal("cus_1", await customers.GetOrCreateAsync(user));

            var request = Assert.Single(stripe.Requests);
            Assert.Contains("email=ann%40example.com", request.Body);
            Assert.Equal($"customer-{user.Value:N}", request.IdempotencyKey);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class OneUser : IUserDirectory
    {
        public Task<UserContact> GetContactAsync(UserId userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserContact("ann@example.com", null));

        public Task AddToSellersAsync(UserId userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingStripe : HttpMessageHandler
    {
        public List<(string Body, string IdempotencyKey)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                await request.Content!.ReadAsStringAsync(cancellationToken),
                request.Headers.GetValues("Idempotency-Key").Single()));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "id": "cus_{{Requests.Count}}", "object": "customer" }""")
            };
        }
    }
}
