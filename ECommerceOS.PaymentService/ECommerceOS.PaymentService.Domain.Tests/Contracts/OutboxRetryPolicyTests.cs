using ECommerceOS.Shared.Contracts.Messaging;
using Xunit;

namespace ECommerceOS.PaymentService.Domain.Tests.Contracts;

public class OutboxRetryPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(8, 640)]
    [InlineData(9, 900)]   // 1280 s capped at 15 min
    [InlineData(500, 900)] // large attempt counts do not overflow
    public void DelayAfter_DoublesUntilTheCap(int failedAttempts, double expectedSeconds)
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions());

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), policy.DelayAfter(failedAttempts));
    }

    [Fact]
    public void NextAttemptAt_StaysWithinTheJitterBand()
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions { JitterFactor = 0.2 });
        var random = new Random(42);

        for (var i = 0; i < 1_000; i++)
        {
            var delay = (policy.NextAttemptAt(Now, 3, random) - Now).TotalSeconds;
            Assert.InRange(delay, 16, 24); // 20 s ± 20%
        }
    }

    [Fact]
    public void NextAttemptAt_WithoutJitter_IsExact()
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions { JitterFactor = 0 });

        Assert.Equal(Now.AddSeconds(10), policy.NextAttemptAt(Now, 2));
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(31, true)]
    public void IsExhausted_AfterMaxAttempts(int failedAttempts, bool expected)
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions { MaxAttempts = 30 });

        Assert.Equal(expected, policy.IsExhausted(failedAttempts));
    }

    [Fact]
    public void IsExhausted_Never_WhenMaxAttemptsIsZero()
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions { MaxAttempts = 0 });

        Assert.False(policy.IsExhausted(10_000));
    }

    [Fact]
    public void DefaultSchedule_SpansAboutSixHours()
    {
        var policy = new OutboxRetryPolicy(new OutboxRetryOptions());

        var total = Enumerable.Range(1, policy.Options.MaxAttempts - 1).Sum(n => policy.DelayAfter(n).TotalHours);

        Assert.InRange(total, 5.5, 6.5);
    }
}
