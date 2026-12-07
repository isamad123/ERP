using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.UnitTests.Time;

namespace Erp.UnitTests.Resilience;

/// <summary>The connectors' circuit breaker of slice S1.53b (NFR-16): opens after failures in a row, pauses with growing waits, one trial after a pause.</summary>
public sealed class ConnectorBreakerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void S153b_NFR_16_three_failures_in_a_row_open_the_breaker_and_a_success_in_between_starts_the_count_again()
    {
        var clock = new FakeClock(Start);
        var b = new ConnectorBreakers(clock);
        var policy = BreakerPolicy.Default;

        Assert.True(b.MayTry("email:smtp:25", policy));
        Assert.Equal(BreakerState.Closed, b.Failed("email:smtp:25", policy, "SocketException"));
        Assert.Equal(BreakerState.Closed, b.Failed("email:smtp:25", policy, "SocketException"));
        b.Succeeded("email:smtp:25");
        Assert.Equal(0, b.View("email:smtp:25").ConsecutiveFailures);

        Assert.Equal(BreakerState.Closed, b.Failed("email:smtp:25", policy, "x"));
        Assert.Equal(BreakerState.Closed, b.Failed("email:smtp:25", policy, "x"));
        Assert.Equal(BreakerState.Open, b.Failed("email:smtp:25", policy, "SocketException: refused"));
        Assert.False(b.MayTry("email:smtp:25", policy));
        Assert.Equal(Start.AddMinutes(1), b.View("email:smtp:25").OpenUntil);
        Assert.Equal("SocketException: refused", b.View("email:smtp:25").LastError);

        // Another connector is not affected.
        Assert.True(b.MayTry("email:other:25", policy));
    }

    [Fact]
    public void S153b_NFR_16_after_the_pause_one_trial_goes_out_a_failed_trial_doubles_the_pause_up_to_the_longest_and_a_good_one_closes()
    {
        var clock = new FakeClock(Start);
        var b = new ConnectorBreakers(clock);
        var policy = BreakerPolicy.Default;
        const string Key = "device:acme:1";
        for (var i = 0; i < 3; i++)
        {
            b.Failed(Key, policy, "errors.hrm.device.unreachable");
        }

        var expectedPauses = new[] { 1, 2, 4, 8, 16, 30, 30 };
        foreach (var minutes in expectedPauses.Skip(1))
        {
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.False(b.MayTry(Key, policy));
            clock.Advance(TimeSpan.FromMinutes(31)); // past any pause
            Assert.True(b.MayTry(Key, policy)); // the one trial
            Assert.Equal(BreakerState.HalfOpen, b.View(Key).State);
            Assert.False(b.MayTry(Key, policy)); // nobody else while the trial runs
            Assert.Equal(BreakerState.Open, b.Failed(Key, policy, "still down"));
            Assert.Equal(clock.UtcNow.AddMinutes(minutes), b.View(Key).OpenUntil);
        }

        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.True(b.MayTry(Key, policy));
        b.Succeeded(Key);
        Assert.Equal(BreakerState.Closed, b.View(Key).State);
        Assert.Equal(0, b.View(Key).Openings);
        Assert.True(b.MayTry(Key, policy));
    }

    [Fact]
    public void S153b_NFR_16_a_trial_that_never_reports_back_is_given_up_after_the_longest_pause()
    {
        var clock = new FakeClock(Start);
        var b = new ConnectorBreakers(clock);
        var policy = new BreakerPolicy(1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
        b.Failed("k", policy, null);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(b.MayTry("k", policy));
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(b.MayTry("k", policy));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(b.MayTry("k", policy));
        Assert.Equal(TimeSpan.FromMinutes(10), policy.Pause(10));
    }
}
