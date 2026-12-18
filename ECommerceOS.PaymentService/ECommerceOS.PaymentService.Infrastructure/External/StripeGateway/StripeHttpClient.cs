using System.Net;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Stripe;

namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

/// <summary>
/// The HTTP pipeline behind <see cref="IStripeClient"/>. There are two retry layers:
/// <list type="bullet">
/// <item>Stripe.net retries network errors, 409 and 5xx (<see cref="StripeSettings.MaxNetworkRetries"/>).</item>
/// <item>Underneath, a handler retries 429 with exponential backoff and jitter, honouring Retry-After
/// (<see cref="StripeSettings.MaxRateLimitRetries"/>).</item>
/// </list>
/// Retrying a POST is safe: each request carries an Idempotency-Key, either ours (transfers, refunds,
/// accounts) or one Stripe.net generates.
/// </summary>
public static class StripeHttpClient
{
    public const string Name = "stripe";

    public static IServiceCollection AddStripeClient(this IServiceCollection services)
    {
        var client = services.AddHttpClient(Name, http => http.Timeout = TimeSpan.FromSeconds(80))
            // The client lives for the whole process (IStripeClient is a singleton), so let the socket
            // handler recycle connections instead of the factory's handler rotation.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        // Replace the generic handler from ServiceDefaults: it would retry 5xx a second time on top of
        // Stripe.net and it does not retry POSTs. Experimental API (EXTEXP0001) for opting one client out.
#pragma warning disable EXTEXP0001
        client.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

        client.AddResilienceHandler("stripe-rate-limit", (pipeline, context) =>
        {
            var settings = context.ServiceProvider.GetRequiredService<IOptions<StripeSettings>>().Value;
            if (settings.MaxRateLimitRetries <= 0)
            {
                return;
            }

            pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests),
                MaxRetryAttempts = settings.MaxRateLimitRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromSeconds(1),
                MaxDelay = TimeSpan.FromSeconds(20),
                ShouldRetryAfterHeader = true
            });
        });

        services.AddSingleton<IStripeClient>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<StripeClientOptions>>().Value;
            var settings = provider.GetRequiredService<IOptions<StripeSettings>>().Value;
            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(Name);

            options.HttpClient = new SystemNetHttpClient(httpClient, settings.MaxNetworkRetries);
            return new StripeClient(options);
        });

        return services;
    }
}
