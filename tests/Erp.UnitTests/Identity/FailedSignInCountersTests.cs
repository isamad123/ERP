using Erp.Kernel.Domain.Identity;

namespace Erp.UnitTests.Identity;

/// <summary>The windows of failed sign-ins per address and step, and the places attempts take in them (slice S1.76b, R-1801 and review M1; FR-HRM-MSEC-08, NFR-05).</summary>
public sealed class FailedSignInCountersTests
{
    private static readonly DateTimeOffset Minute = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Long enough never to end in a test that expects an answer.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<int?> Enter(FailedSignInCounters c, string key, int limit, DateTimeOffset at) => c.EnterAsync(key, limit, Patience, () => at, Ct);

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_failures_close_a_key_at_the_limit_until_the_next_minute_and_never_another_key()
    {
        var counters = new FailedSignInCounters(TimeProvider.System);
        Assert.Null(await Enter(counters, "a", 2, Minute));
        Assert.False(counters.Leave("a", 2, failed: true, Minute));
        Assert.Null(await Enter(counters, "a", 2, Minute));
        Assert.True(counters.Leave("a", 2, failed: true, Minute.AddSeconds(10))); // the one that reaches the limit is told, once
        Assert.Equal(48, await Enter(counters, "a", 2, Minute.AddSeconds(12)));
        Assert.Null(await Enter(counters, "b", 2, Minute.AddSeconds(12)));
        Assert.Equal(1, await Enter(counters, "a", 2, Minute.AddSeconds(59)));
        Assert.Null(await Enter(counters, "a", 2, Minute.AddSeconds(60)));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_M1_attempts_sent_at_once_hold_places_so_the_limit_is_never_passed_and_the_waiting_ones_are_refused_together()
    {
        var counters = new FailedSignInCounters(TimeProvider.System);
        var all = Enumerable.Range(0, 50).Select(_ => Enter(counters, "a", 5, Minute)).ToList();
        Assert.Equal(5, all.Count(t => t.IsCompleted)); // five are let in; nobody else is checked until one of them is answered
        Assert.All(all.Take(5), t => Assert.True(t.IsCompletedSuccessfully));
        for (var i = 0; i < 4; i++)
        {
            Assert.False(counters.Leave("a", 5, failed: true, Minute)); // a failure frees nothing
        }

        Assert.Equal(5, all.Count(t => t.IsCompleted));
        Assert.True(counters.Leave("a", 5, failed: true, Minute));
        var answers = await Task.WhenAll(all);
        Assert.Equal(5, answers.Count(a => a is null));
        Assert.Equal(45, answers.Count(a => a == 60));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_M1_right_passwords_give_their_places_back_so_an_office_waits_a_moment_and_nobody_is_refused()
    {
        var counters = new FailedSignInCounters(TimeProvider.System);
        var all = Enumerable.Range(0, 50).Select(_ => Enter(counters, "a", 5, Minute)).ToList();
        for (var i = 0; i < 50; i++)
        {
            Assert.Null(await all[i]); // in the order they came: each answer lets the next one in
            Assert.False(counters.Leave("a", 5, failed: false, Minute.AddSeconds(i * 2))); // ... also into the next minute
        }

        // One of them mistyped: a failure counts, the others still go on.
        Assert.Null(await Enter(counters, "b", 2, Minute));
        Assert.Null(await Enter(counters, "b", 2, Minute));
        var third = Enter(counters, "b", 2, Minute);
        Assert.False(third.IsCompleted);
        Assert.False(counters.Leave("b", 2, failed: true, Minute));
        Assert.False(third.IsCompleted);
        Assert.False(counters.Leave("b", 2, failed: false, Minute));
        Assert.Null(await third);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_M1_a_caller_that_goes_away_or_waits_too_long_takes_no_place()
    {
        var counters = new FailedSignInCounters(TimeProvider.System);
        Assert.Null(await Enter(counters, "a", 1, Minute));
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var left = counters.EnterAsync("a", 1, Patience, () => Minute, gone.Token);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        Assert.Equal(45, await counters.EnterAsync("a", 1, TimeSpan.FromMilliseconds(1), () => Minute.AddSeconds(15), Ct));
        var next = Enter(counters, "a", 1, Minute);
        Assert.False(counters.Leave("a", 1, failed: false, Minute));
        Assert.Null(await next); // the place went past the two that had left
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_M1_an_attempt_begun_in_one_minute_keeps_its_place_in_the_next_and_its_failure_counts_there()
    {
        var counters = new FailedSignInCounters(TimeProvider.System);
        Assert.Null(await Enter(counters, "a", 2, Minute.AddSeconds(59)));
        Assert.Null(await Enter(counters, "a", 2, Minute.AddSeconds(60)));
        var third = Enter(counters, "a", 2, Minute.AddSeconds(60));
        Assert.False(third.IsCompleted);
        Assert.False(counters.Leave("a", 2, failed: true, Minute.AddSeconds(61)));
        Assert.True(counters.Leave("a", 2, failed: true, Minute.AddSeconds(62)));
        Assert.Equal(60, await third);
    }
}
