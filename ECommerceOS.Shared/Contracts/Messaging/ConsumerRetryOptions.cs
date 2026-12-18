namespace ECommerceOS.Shared.Contracts.Messaging;

/// <summary>
/// Configuration section <c>Messaging:Retry</c>: exponential retry for Kafka and in-process consumers and sagas.
/// While a Kafka message is retried its partition waits, so keep the total retry time short.
/// The limit does not apply to Kafka messages while the database or the Schema Registry is unreachable: those wait until it is back.
/// </summary>
public sealed class ConsumerRetryOptions
{
    public const string SectionName = "Messaging:Retry";

    public int RetryLimit { get; set; } = 5;
    public double MinIntervalSeconds { get; set; } = 0.5;
    public double MaxIntervalSeconds { get; set; } = 30;
    public double IntervalDeltaSeconds { get; set; } = 1;

    /// <summary>Longest pause between attempts while the database or the Schema Registry is unreachable; pauses start at 1 second and double.</summary>
    public double OutageMaxIntervalSeconds { get; set; } = 30;
}
