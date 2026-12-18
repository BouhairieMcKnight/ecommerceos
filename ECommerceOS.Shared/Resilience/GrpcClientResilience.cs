using Grpc.Core;
using Grpc.Net.Client.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ECommerceOS.Shared.Resilience;

/// <summary>Configuration section <c>Grpc:Retry</c>.</summary>
public sealed class GrpcRetryOptions
{
    public const string SectionName = "Grpc:Retry";

    /// <summary>Total attempts including the first call.</summary>
    public int MaxAttempts { get; set; } = 4;
    public double InitialBackoffSeconds { get; set; } = 0.5;
    public double MaxBackoffSeconds { get; set; } = 5;
    public double BackoffMultiplier { get; set; } = 2;

    /// <summary>Applied to calls that set no deadline themselves; covers all attempts together.</summary>
    public double DefaultDeadlineSeconds { get; set; } = 30;
}

public static class GrpcClientResilience
{
    /// <summary>
    /// Retries a gRPC client's calls with exponential backoff when the server is unavailable.
    /// gRPC randomizes each delay between 0 and the current backoff (jitter), and only retries a call
    /// whose response has not started, so a request the server has begun answering is never sent twice.
    /// Also replaces the generic HTTP resilience handler: it retries POST (every gRPC call is a POST) and
    /// does not understand gRPC status codes.
    /// </summary>
    public static IHttpClientBuilder AddGrpcRetryPolicy(this IHttpClientBuilder builder)
    {
        builder.Services.AddOptions<GrpcRetryOptions>().BindConfiguration(GrpcRetryOptions.SectionName);

        // Experimental API (EXTEXP0001), but it is the supported way to opt one client out of the
        // resilience handler that ServiceDefaults adds to every HttpClient.
#pragma warning disable EXTEXP0001
        builder.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

        builder.ConfigureChannel((services, channel) =>
        {
            var retry = services.GetRequiredService<IOptions<GrpcRetryOptions>>().Value;
            channel.MaxRetryAttempts = retry.MaxAttempts;
            channel.ServiceConfig = new ServiceConfig
            {
                MethodConfigs =
                {
                    new MethodConfig
                    {
                        Names = { MethodName.Default },
                        RetryPolicy = new RetryPolicy
                        {
                            MaxAttempts = retry.MaxAttempts,
                            InitialBackoff = TimeSpan.FromSeconds(retry.InitialBackoffSeconds),
                            MaxBackoff = TimeSpan.FromSeconds(retry.MaxBackoffSeconds),
                            BackoffMultiplier = retry.BackoffMultiplier,
                            RetryableStatusCodes = { StatusCode.Unavailable }
                        }
                    }
                }
            };
        });

        builder.Services.Configure<Grpc.Net.ClientFactory.GrpcClientFactoryOptions>(builder.Name, options =>
            options.CallOptionsActions.Add(context =>
            {
                if (context.CallOptions.Deadline is null)
                {
                    var retry = context.ServiceProvider.GetRequiredService<IOptions<GrpcRetryOptions>>().Value;
                    context.CallOptions = context.CallOptions.WithDeadline(
                        DateTime.UtcNow.AddSeconds(retry.DefaultDeadlineSeconds));
                }
            }));

        return builder;
    }
}
