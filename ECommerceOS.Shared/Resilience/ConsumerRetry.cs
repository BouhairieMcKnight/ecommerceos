using System.Data.Common;
using System.Net.Sockets;
using ECommerceOS.Shared.Contracts.Messaging;
using MassTransit;
using MassTransit.RetryPolicies;
using Microsoft.Extensions.Options;

namespace ECommerceOS.Shared.Resilience;

/// <summary>
/// Exponential retry for consumers and sagas (<see cref="ConsumerRetryOptions"/>, section <c>Messaging:Retry</c>).
/// Retries happen in process. Errors that a retry cannot fix fail at once.
/// </summary>
public static class ConsumerRetry
{
    /// <summary>For the in-process bus: gives up after the retry limit. The checkout recovery jobs send lost commands again.</summary>
    public static void UseConsumerRetry(this IConsumePipeConfigurator configurator, IServiceProvider services) =>
        Configure(configurator, services, waitForDatabase: false);

    /// <summary>
    /// For Kafka endpoints, where a message that fails is skipped for good. Gives up after the retry limit too, except
    /// while the database is unreachable: then the message, and its partition, wait until the database is back.
    /// </summary>
    public static void UseKafkaConsumerRetry(this IConsumePipeConfigurator configurator, IServiceProvider services) =>
        Configure(configurator, services, waitForDatabase: true);

    /// <summary>
    /// Lets a message that waits for the database or the Schema Registry go when its consumer stops (shutdown, or Kafka's poll limit).
    /// It is not committed, so Kafka delivers it again. Must stay below the host's 30 second shutdown timeout.
    /// </summary>
    public static void ReleaseWaitingMessagesOnStop(this IServiceCollection services) =>
        services.AddOptions<MassTransitHostOptions>()
            .Configure(options => options.ConsumerStopTimeout = TimeSpan.FromSeconds(10));

    private static void Configure(IConsumePipeConfigurator configurator, IServiceProvider services, bool waitForDatabase)
    {
        var options = services.GetRequiredService<IOptions<ConsumerRetryOptions>>().Value;

        configurator.UseMessageRetry(retry =>
        {
            retry.SetRetryPolicy(filter =>
            {
                var limited = new ExponentialRetryPolicy(
                    filter,
                    options.RetryLimit,
                    TimeSpan.FromSeconds(options.MinIntervalSeconds),
                    TimeSpan.FromSeconds(options.MaxIntervalSeconds),
                    TimeSpan.FromSeconds(options.IntervalDeltaSeconds));

                return waitForDatabase
                    ? new WaitForDatabaseRetryPolicy(limited, TimeSpan.FromSeconds(options.OutageMaxIntervalSeconds))
                    : limited;
            });

            // A saga event that does not apply in the current state (common when a topic is replayed),
            // invalid input and malformed values fail the same way on every attempt.
            retry.Ignore<UnhandledEventException>();
            retry.Ignore<FluentValidation.ValidationException>();
            retry.Ignore<ArgumentException>();
            retry.Ignore<FormatException>();
        });
    }
}

/// <summary>Retries without limit while the database is unreachable. Other errors are counted and handled by the given policy.</summary>
public sealed class WaitForDatabaseRetryPolicy(ExponentialRetryPolicy limited, TimeSpan maxInterval) : IRetryPolicy
{
    public RetryPolicyContext<T> CreatePolicyContext<T>(T context) where T : class, PipeContext =>
        new PolicyContext<T>(this, context);

    public bool IsHandled(Exception exception) => IsDatabaseUnreachable(exception) || limited.IsHandled(exception);

    public void Probe(ProbeContext context)
    {
        context.Set(new { Policy = "WaitForDatabase", MaxInterval = maxInterval });
        ((IProbeSite)limited).Probe(context);
    }

    /// <summary>
    /// True when the database could not be reached, dropped the connection, did not answer in time, or is starting or
    /// stopping. An error it returned for a statement, such as a constraint violation or a deadlock, is not an outage.
    /// </summary>
    public static bool IsDatabaseUnreachable(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is not DbException database)
            {
                continue; // EF Core wraps the driver's exception.
            }

            if (database.SqlState is { Length: > 0 } state)
            {
                // Connection errors, shutdown, crash, still starting, too many connections.
                return state.StartsWith("08", StringComparison.Ordinal)
                       || state is "57P01" or "57P02" or "57P03" or "53300";
            }

            if (database.InnerException is SocketException or IOException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>1 second, doubling up to the maximum, with some spread.</summary>
    internal static TimeSpan OutageDelay(int attempt, TimeSpan maxInterval)
    {
        var seconds = Math.Min(Math.Pow(2, Math.Min(attempt - 1, 30)), maxInterval.TotalSeconds);
        return TimeSpan.FromSeconds(seconds * (0.75 + Random.Shared.NextDouble() * 0.5));
    }

    private TimeSpan Delay(int failures, int outages, bool isOutage)
    {
        if (!isOutage)
        {
            return limited.GetRetryInterval(failures - 1);
        }

        return OutageDelay(outages, maxInterval);
    }

    private sealed class PolicyContext<T>(WaitForDatabaseRetryPolicy policy, T context)
        : BaseRetryPolicyContext<T>(policy, context) where T : class, PipeContext
    {
        protected override RetryContext<T> CreateRetryContext(Exception exception, CancellationToken cancellationToken)
        {
            var isOutage = IsDatabaseUnreachable(exception);
            return new Attempt<T>(policy, Context, exception, 0, isOutage ? 0 : 1, isOutage ? 1 : 0, cancellationToken);
        }
    }

    /// <param name="failures">Ordinary errors so far; only these count towards the limit.</param>
    /// <param name="outages">Attempts in a row that found the database unreachable.</param>
    private sealed class Attempt<T>(
        WaitForDatabaseRetryPolicy policy, T context, Exception exception, int retryCount, int failures, int outages,
        CancellationToken cancellationToken)
        : BaseRetryContext<T>(context, exception, retryCount, cancellationToken), RetryContext<T>
        where T : class, PipeContext
    {
        public override TimeSpan? Delay { get; } = policy.Delay(failures, outages, outages > 0);

        public bool CanRetry(Exception exception, out RetryContext<T> retryContext)
        {
            var isOutage = IsDatabaseUnreachable(exception);
            var (nextFailures, nextOutages) = isOutage ? (failures, outages + 1) : (failures + 1, 0);
            retryContext = new Attempt<T>(policy, Context, exception, RetryCount + 1, nextFailures, nextOutages, CancellationToken);

            return isOutage || (nextFailures <= policy.Limit && policy.IsHandled(exception));
        }
    }

    private int Limit => limited.RetryLimit;
}
