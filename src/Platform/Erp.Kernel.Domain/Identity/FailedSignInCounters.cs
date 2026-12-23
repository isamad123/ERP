using Erp.Kernel.Domain.Sync;

namespace Erp.Kernel.Domain.Identity;

/// <summary>
/// Failed sign-in answers per caller address and sign-in step in fixed one-minute windows (slice S1.76b, R-1801, closing R-574; FR-HRM-MSEC-08, NFR-05). The lockout of
/// S1.05 stops guesses against one account; this stops one address from trying a few passwords on very many accounts. Only failures count, so an office whose people share
/// one address is not slowed by their successful sign-ins. One instance per API host, in memory and not shared between hosts, like the phone limits (R-715); attempts already
/// running when the limit is reached still finish, so a burst can pass it by the number of requests the host checks at once.
/// </summary>
public sealed class FailedSignInCounters
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private long _minute = long.MinValue;

    /// <summary>The seconds to wait when <paramref name="key"/> has reached the limit in this minute; null when the attempt may go on.</summary>
    public int? Blocked(string key, int limit, DateTimeOffset now)
    {
        lock (_gate)
        {
            Turn(now);
            return _failures.GetValueOrDefault(key) >= limit ? RateWindows.RetryAfterSeconds(now) : null;
        }
    }

    /// <summary>Counts one failed answer; true when it is the one that reaches the limit (the caller logs once).</summary>
    public bool Count(string key, int limit, DateTimeOffset now)
    {
        lock (_gate)
        {
            Turn(now);
            var n = _failures.GetValueOrDefault(key) + 1;
            _failures[key] = n;
            return n == limit;
        }
    }

    private void Turn(DateTimeOffset now)
    {
        var minute = RateWindows.Minute(now);
        if (minute != _minute)
        {
            _minute = minute;
            _failures.Clear();
        }
    }
}
