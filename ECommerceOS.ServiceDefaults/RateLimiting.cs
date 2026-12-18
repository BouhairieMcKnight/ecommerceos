using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using ECommerceOS.Shared.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ECommerceOS.ServiceDefaults;

/// <summary>Configuration section <c>RateLimiting</c>. Every value can be overridden per environment.</summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Every request to a service, per signed-in user (or per client IP when anonymous):
    /// bursts of 100, then 20 requests per second.
    /// </summary>
    public TokenBucketSettings Global { get; set; } = new() { TokenLimit = 100, TokensPerPeriod = 20, ReplenishmentPeriodSeconds = 1 };

    /// <summary><see cref="RateLimitPolicies.Payments"/>: 20 per minute per user.</summary>
    public WindowSettings Payments { get; set; } = new() { PermitLimit = 20, WindowSeconds = 60 };

    /// <summary><see cref="RateLimitPolicies.Uploads"/>: 30 per minute per user.</summary>
    public WindowSettings Uploads { get; set; } = new() { PermitLimit = 30, WindowSeconds = 60 };

    /// <summary>Gateway only: every request per client IP: bursts of 200, then 50 requests per second.</summary>
    public TokenBucketSettings Edge { get; set; } = new() { TokenLimit = 200, TokensPerPeriod = 50, ReplenishmentPeriodSeconds = 1 };

    /// <summary>
    /// Never limited: health probes and the Stripe webhook (Stripe retries on its own and the payload is
    /// signature-checked). gRPC calls between services are not limited either.
    /// </summary>
    public string[] ExemptPaths { get; set; } = ["/alive", "/health", "/stripe/webhook-endpoint", "/webhook"];
}

public sealed class TokenBucketSettings
{
    public int TokenLimit { get; set; }
    public int TokensPerPeriod { get; set; }
    public double ReplenishmentPeriodSeconds { get; set; } = 1;

    internal TokenBucketRateLimiterOptions ToOptions() => new()
    {
        TokenLimit = TokenLimit,
        TokensPerPeriod = TokensPerPeriod,
        ReplenishmentPeriod = TimeSpan.FromSeconds(ReplenishmentPeriodSeconds),
        QueueLimit = 0,
        AutoReplenishment = true
    };
}

public sealed class WindowSettings
{
    public int PermitLimit { get; set; }
    public double WindowSeconds { get; set; } = 60;

    /// <summary>
    /// <see cref="PermitLimit"/> requests at once, then one more every WindowSeconds / PermitLimit.
    /// That is PermitLimit per window without a window boundary to game. A token bucket also tells the
    /// client when the next request will be allowed (Retry-After); a sliding window does not.
    /// </summary>
    internal TokenBucketRateLimiterOptions ToOptions() => new()
    {
        TokenLimit = PermitLimit,
        TokensPerPeriod = 1,
        ReplenishmentPeriod = TimeSpan.FromSeconds(WindowSeconds / Math.Max(1, PermitLimit)),
        QueueLimit = 0,
        AutoReplenishment = true
    };
}

/// <summary>
/// Request rate limiting. Limits are kept in memory per process, so with N instances of a service a client
/// can make up to N times the configured rate. Rejected requests get 429 with a Retry-After header.
/// </summary>
public static class RateLimitingExtensions
{
    /// <summary>
    /// For the domain services: a global per-user (or per-IP) limit plus the named policies in
    /// <see cref="RateLimitPolicies"/>, attached to endpoints with <c>RequireRateLimiting</c>.
    /// Call <c>app.UseRateLimiter()</c> after <c>UseAuthentication()</c>.
    /// </summary>
    public static TBuilder AddServiceRateLimiting<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        AddCommon(builder);

        builder.Services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>>((options, settings) =>
            {
                var limits = settings.Value;
                if (!limits.Enabled)
                {
                    return;
                }

                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsExempt(context, limits)
                        ? RateLimitPartition.GetNoLimiter("exempt")
                        : RateLimitPartition.GetTokenBucketLimiter(UserOrClientKey(context), _ => limits.Global.ToOptions()));

                options.AddPolicy(RateLimitPolicies.Payments, context =>
                    RateLimitPartition.GetTokenBucketLimiter(UserOrClientKey(context), _ => limits.Payments.ToOptions()));
                options.AddPolicy(RateLimitPolicies.Uploads, context =>
                    RateLimitPartition.GetTokenBucketLimiter(UserOrClientKey(context), _ => limits.Uploads.ToOptions()));
            });

        return builder;
    }

    /// <summary>
    /// For the gateway: a per-IP limit on everything. Ocelot does not use endpoint routing, so it is a global limiter.
    /// Call <c>app.UseRateLimiter()</c> before <c>UseOcelot()</c>.
    /// </summary>
    public static TBuilder AddGatewayRateLimiting<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        AddCommon(builder);

        builder.Services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>>((options, settings) =>
            {
                var limits = settings.Value;
                if (!limits.Enabled)
                {
                    return;
                }

                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsExempt(context, limits)
                        ? RateLimitPartition.GetNoLimiter("exempt")
                        : RateLimitPartition.GetTokenBucketLimiter(ClientKey(context), _ => limits.Edge.ToOptions()));
            });

        return builder;
    }

    private static void AddCommon(IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<RateLimitingOptions>().BindConfiguration(RateLimitingOptions.SectionName);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = WriteRejectionAsync;
        });
    }

    private static async ValueTask WriteRejectionAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var context = rejected.HttpContext;
        string? detail = null;

        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            detail = $"Too many requests. Retry after {seconds} seconds.";
        }

        context.RequestServices.GetService<ILoggerFactory>()?
            .CreateLogger("ECommerceOS.RateLimiting")
            .LogWarning("Rate limit exceeded for {Method} {Path} ({Partition})",
                context.Request.Method, context.Request.Path, PartitionKind(context));

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Too many requests",
            Detail = detail ?? "Too many requests. Slow down and try again.",
            Type = "https://tools.ietf.org/html/rfc6585#section-4"
        };

        var problemDetails = context.RequestServices.GetService<IProblemDetailsService>();
        if (problemDetails is null
            || !await problemDetails.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem }))
        {
            await context.Response.WriteAsJsonAsync(problem, cancellationToken);
        }
    }

    private static bool IsExempt(HttpContext context, RateLimitingOptions limits)
    {
        // Service-to-service gRPC calls (checkout, inventory reservation) are not client traffic.
        if (context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        foreach (var path in limits.ExemptPaths)
        {
            if (context.Request.Path.StartsWithSegments(path, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string UserOrClientKey(HttpContext context)
    {
        var userId = context.User.Identity?.IsAuthenticated == true
            ? context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub")
            : null;

        return userId is not null ? $"user:{userId}" : ClientKey(context);
    }

    /// <summary>The client IP: behind the load balancer and gateway this relies on forwarded headers (see AddForwardedHeaders).</summary>
    private static string ClientKey(HttpContext context) =>
        $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

    private static string PartitionKind(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ? "user" : "anonymous";
}
