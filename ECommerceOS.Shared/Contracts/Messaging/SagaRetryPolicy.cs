namespace ECommerceOS.Shared.Contracts.Messaging;

/// <summary>
/// When a saga re-sends a command that was never answered. Commands travel over an in-memory bus, so they are lost
/// when the process stops; the saga row remembers that an answer is still due.
/// </summary>
public static class SagaRetryPolicy
{
    /// <summary>With doubling delays capped at an hour, these span a little over a day.</summary>
    public const int MaxAttempts = 30;

    // Longer than the in-process consumer retries, so a command that is still being worked on is not sent again.
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromHours(1);

    /// <summary>Null once the attempts are used up and a person has to look at it.</summary>
    public static DateTimeOffset? NextAttemptAt(DateTimeOffset now, int attempts)
    {
        if (attempts >= MaxAttempts) return null;
        var delay = FirstDelay * Math.Pow(2, Math.Min(attempts, 10));
        return now + (delay < MaxDelay ? delay : MaxDelay);
    }
}
