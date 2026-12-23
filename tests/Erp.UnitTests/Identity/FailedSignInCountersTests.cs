using Erp.Kernel.Domain.Identity;

namespace Erp.UnitTests.Identity;

/// <summary>The windows of failed sign-ins per address and step (slice S1.76b, R-1801; FR-HRM-MSEC-08, NFR-05).</summary>
public sealed class FailedSignInCountersTests
{
    private static readonly DateTimeOffset Minute = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public void FR_HRM_MSEC_08_S176b_failures_close_a_key_at_the_limit_until_the_next_minute_and_never_another_key()
    {
        var counters = new FailedSignInCounters();
        Assert.Null(counters.Blocked("a", 2, Minute));
        Assert.False(counters.Count("a", 2, Minute));
        Assert.Null(counters.Blocked("a", 2, Minute));
        Assert.True(counters.Count("a", 2, Minute.AddSeconds(10))); // the one that reaches the limit is told, once
        Assert.False(counters.Count("a", 2, Minute.AddSeconds(11))); // one that was already running
        Assert.Equal(48, counters.Blocked("a", 2, Minute.AddSeconds(12)));
        Assert.Null(counters.Blocked("b", 2, Minute.AddSeconds(12)));
        Assert.Equal(1, counters.Blocked("a", 2, Minute.AddSeconds(59)));
        Assert.Null(counters.Blocked("a", 2, Minute.AddSeconds(60)));
    }
}
