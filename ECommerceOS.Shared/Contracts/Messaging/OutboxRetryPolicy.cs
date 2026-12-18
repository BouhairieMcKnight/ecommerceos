namespace ECommerceOS.Shared.Contracts.Messaging;

/// <summary>Configuration section <c>Outbox:Retry</c>.</summary>
public sealed class OutboxRetryOptions
{
    public const string SectionName = "Outbox:Retry";

    /// <summary>Delay before the first retry; it doubles after every failed attempt.</summary>
    public double BaseDelaySeconds { get; set; } = 5;

    /// <summary>Upper bound for a single delay.</summary>
    public double MaxDelaySeconds { get; set; } = 900;

    /// <summary>
    /// Attempts after which a message is no longer published automatically (it stays in the table with its
    /// last error). With the defaults, 30 attempts span roughly six hours. 0 means retry forever.
    /// </summary>
    public int MaxAttempts { get; set; } = 30;

    /// <summary>Random spread applied to each delay (0.2 = ±20%), so failed messages do not retry in lockstep.</summary>
    public double JitterFactor { get; set; } = 0.2;
}

/// <summary>
/// Exponential backoff for outbox messages that fail to publish. Each failure stores
/// <c>next_attempt_at</c>; the publisher only picks messages whose time has come.
/// </summary>
public sealed class OutboxRetryPolicy(OutboxRetryOptions options)
{
    /// <summary>Selects due messages. Parameters: <c>@Now</c>, <c>@MaxAttempts</c>, <c>@BatchSize</c>.</summary>
    public const string SelectDueSql =
        """
        SELECT
            message_id AS MessageId,
            type AS Type,
            integration_event AS IntegrationEvent,
            processed_on AS ProcessedOn,
            attempts AS Attempts,
            error AS Error,
            next_attempt_at AS NextAttemptAt,
            created_at AS CreatedAt
        FROM outbox_messages
        WHERE processed_on IS NULL
          AND (@MaxAttempts = 0 OR attempts < @MaxAttempts)
          AND (next_attempt_at IS NULL OR next_attempt_at <= @Now)
        ORDER BY created_at
        LIMIT @BatchSize
        FOR UPDATE SKIP LOCKED
        """;

    /// <summary>Records one publish result. Parameters: <c>@Id</c>, <c>@ProcessedOn</c>, <c>@Error</c>, <c>@Attempts</c>, <c>@NextAttemptAt</c>.</summary>
    public const string RecordResultSql =
        """
        UPDATE outbox_messages
        SET processed_on = @ProcessedOn,
            error = @Error,
            attempts = @Attempts,
            next_attempt_at = @NextAttemptAt
        WHERE message_id = @Id
        """;

    /// <summary>
    /// Adds the retry column to outbox tables created before it existed. The schemas are created with
    /// EnsureCreated, which does not alter existing tables.
    /// </summary>
    public static string EnsureColumnSql(string columnType) =>
        $"ALTER TABLE outbox_messages ADD COLUMN IF NOT EXISTS next_attempt_at {columnType} NULL";

    public OutboxRetryOptions Options { get; } = options;

    /// <summary>Delay after the given number of failed attempts (1 = first failure), without jitter.</summary>
    public TimeSpan DelayAfter(int failedAttempts)
    {
        if (failedAttempts < 1) return TimeSpan.Zero;

        // Cap the exponent so the power cannot overflow for large attempt counts.
        var exponent = Math.Min(failedAttempts - 1, 30);
        var seconds = Math.Min(Options.BaseDelaySeconds * Math.Pow(2, exponent), Options.MaxDelaySeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>When the next attempt is due after a failure, with jitter.</summary>
    public DateTime NextAttemptAt(DateTime nowUtc, int failedAttempts, Random? random = null)
    {
        var delay = DelayAfter(failedAttempts).TotalSeconds;
        var jitter = Math.Clamp(Options.JitterFactor, 0, 1);
        var factor = 1 + jitter * (2 * (random ?? Random.Shared).NextDouble() - 1);
        return nowUtc.AddSeconds(delay * factor);
    }

    /// <summary>True when this failure used up the last automatic attempt.</summary>
    public bool IsExhausted(int failedAttempts) => Options.MaxAttempts > 0 && failedAttempts >= Options.MaxAttempts;
}
