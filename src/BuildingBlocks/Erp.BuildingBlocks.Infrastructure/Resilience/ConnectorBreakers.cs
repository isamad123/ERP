using System.Collections.Concurrent;
using Erp.BuildingBlocks.Domain.Time;

namespace Erp.BuildingBlocks.Infrastructure.Resilience;

/// <summary>The state of one connector's breaker.</summary>
public enum BreakerState
{
    /// <summary>Calls go through; consecutive failures are counted.</summary>
    Closed,

    /// <summary>Calls are paused until the pause ends.</summary>
    Open,

    /// <summary>The pause ended and one trial call is under way; its result closes or reopens the breaker.</summary>
    HalfOpen,
}

/// <summary>
/// When a breaker opens and how long it pauses (slice S1.53b, NFR-16): <see cref="FailuresToOpen"/> failures in a row open it for
/// <see cref="FirstPause"/>; each failed trial after a pause doubles the pause, never beyond <see cref="LongestPause"/>.
/// </summary>
public sealed record BreakerPolicy(int FailuresToOpen, TimeSpan FirstPause, TimeSpan LongestPause)
{
    /// <summary>Three failures in a row open the breaker for 1 minute, then 2, 4, 8 and 16 minutes, at most 30.</summary>
    public static BreakerPolicy Default { get; } = new(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));

    /// <summary>The pause after the breaker opened for the <paramref name="openings"/>-th time in a row (1 = first).</summary>
    public TimeSpan Pause(int openings)
    {
        var pause = FirstPause;
        for (var i = 1; i < openings && pause < LongestPause; i++)
        {
            pause += pause;
        }

        return pause < LongestPause ? pause : LongestPause;
    }
}

/// <summary>What a breaker says now, for logs and tests.</summary>
public sealed record BreakerView(string Key, BreakerState State, int ConsecutiveFailures, int Openings, DateTimeOffset? OpenUntil, string? LastError);

/// <summary>
/// Circuit breakers of the outbound connectors (slice S1.53b, NFR-16): the mail server of the e-mail sender and each attendance
/// device the sync job reads. A connector that keeps failing is paused, with growing pauses, instead of being tried on every run;
/// after a pause one trial call decides whether it is back. Business actions never call a connector directly (they write rows that
/// the jobs send or read later), so a paused connector delays delivery and never blocks an action. The state is kept in the worker
/// process (one instance per host): a restarted or second worker starts closed, which at worst costs a few more failed calls.
/// Keys are chosen by the caller (for example <c>email:host:port</c>, <c>device:customer:id</c>).
/// </summary>
public sealed class ConnectorBreakers(IClock clock)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public BreakerState State;
        public int Failures;
        public int Openings;
        public DateTimeOffset? OpenUntil;
        public DateTimeOffset? TrialStartedAt;
        public long Trial;
        public string? LastError;
    }

    /// <summary>
    /// True when a call may go out now. Closed: always. Open: false until the pause ends; then the breaker turns half-open and this
    /// caller makes the one trial call (a trial that never reports back is given up after the longest pause).
    /// </summary>
    public bool MayTry(string key, BreakerPolicy policy) => MayTry(key, policy, out _);

    /// <summary>
    /// As <see cref="MayTry(string, BreakerPolicy)"/>; <paramref name="trial"/> names the trial this caller holds (0 when the call is not a trial), for
    /// <see cref="NoVerdict"/>.
    /// </summary>
    public bool MayTry(string key, BreakerPolicy policy, out long trial)
    {
        trial = 0;
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(policy);
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        var now = clock.UtcNow;
        lock (entry)
        {
            switch (entry.State)
            {
                case BreakerState.Closed:
                    return true;
                case BreakerState.Open when entry.OpenUntil is { } until && now < until:
                    return false;
                case BreakerState.HalfOpen when entry.TrialStartedAt is { } started && now - started < policy.LongestPause:
                    return false;
                default:
                    entry.State = BreakerState.HalfOpen;
                    entry.TrialStartedAt = now;
                    trial = ++entry.Trial;
                    return true;
            }
        }
    }

    /// <summary>
    /// The caller that holds the trial ended without calling the connector (nothing was due to it, another run took the work, an error before
    /// the call): the breaker goes back to open with its pause already over, so the next caller makes the trial at once (review S1.53b finding 4).
    /// Does nothing unless the breaker is still half-open with this caller's <paramref name="trial"/> (0 = the caller held no trial).
    /// </summary>
    public void NoVerdict(string key, long trial)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return;
        }

        lock (entry)
        {
            if (trial != 0 && entry.State == BreakerState.HalfOpen && entry.Trial == trial)
            {
                entry.State = BreakerState.Open;
                entry.OpenUntil = clock.UtcNow;
                entry.TrialStartedAt = null;
            }
        }
    }

    /// <summary>A call went through: the breaker closes and forgets earlier failures.</summary>
    public void Succeeded(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return;
        }

        lock (entry)
        {
            entry.State = BreakerState.Closed;
            entry.Failures = 0;
            entry.Openings = 0;
            entry.OpenUntil = null;
            entry.TrialStartedAt = null;
            entry.LastError = null;
        }
    }

    /// <summary>
    /// A call failed because the connector could not be reached (not because it refused one message). Returns the state after
    /// the failure: open when this failure reached <see cref="BreakerPolicy.FailuresToOpen"/> or ended a trial.
    /// </summary>
    public BreakerState Failed(string key, BreakerPolicy policy, string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(policy);
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        var now = clock.UtcNow;
        lock (entry)
        {
            entry.LastError = error;
            entry.Failures++;

            // Review S1.53b finding 3: a call that was already under way when the breaker opened reports late; it is counted, but only the
            // threshold (closed) or a failed trial (half-open) opens the breaker and lengthens the pause.
            if (entry.State == BreakerState.HalfOpen || (entry.State == BreakerState.Closed && entry.Failures >= policy.FailuresToOpen))
            {
                entry.Openings++;
                entry.State = BreakerState.Open;
                entry.OpenUntil = now + policy.Pause(entry.Openings);
                entry.TrialStartedAt = null;
            }

            return entry.State;
        }
    }

    /// <summary>The breaker of <paramref name="key"/> as it stands (closed with no failures when never used).</summary>
    public BreakerView View(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return new BreakerView(key, BreakerState.Closed, 0, 0, null, null);
        }

        lock (entry)
        {
            return new BreakerView(key, entry.State, entry.Failures, entry.Openings, entry.OpenUntil, entry.LastError);
        }
    }
}
