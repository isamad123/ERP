using Erp.Kernel.Domain.Sync;

namespace Erp.Kernel.Domain.Identity;

/// <summary>
/// Failed sign-in answers per key (the caller's address and the sign-in step) in fixed one-minute windows (slice S1.76b, R-1801, closing R-574; FR-HRM-MSEC-08, NFR-05). The lockout of
/// S1.05 stops guesses against one account; this stops one address from trying a few passwords on very many accounts.
/// <para>An attempt <b>takes a place before any work</b> and gives it back when its answer is not a failure, so failures and attempts under way together never pass the limit, however many
/// requests arrive at once (review S1.76b M1). When every place is taken by attempts still under way, a request waits for one: an office whose people share an address and sign in with the
/// right passwords in the same seconds is slowed for a moment, never refused. When the failures reach the limit, everybody waiting is refused at once.</para>
/// <para>One instance per API host, in memory and not shared between hosts, like the phone limits (R-715).</para>
/// </summary>
public sealed class FailedSignInCounters(TimeProvider time)
{
    private readonly object _gate = new();
    private Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private long _minute = long.MinValue;

    private sealed class Window
    {
        public int Failures;
        public int UnderWay;
        public readonly Queue<TaskCompletionSource<bool>> Waiting = new();
    }

    /// <summary>
    /// Takes a place for one attempt: null when it may go on (the caller must call <see cref="Leave"/>), else the seconds until the next minute. Waits at most <paramref name="patience"/>
    /// for a place while the limit is not reached; <paramref name="now"/> is the company-wide injected clock, the waiting itself is real time.
    /// </summary>
    public async Task<int?> EnterAsync(string key, int limit, TimeSpan patience, Func<DateTimeOffset> now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(now);
        TaskCompletionSource<bool> place;
        lock (_gate)
        {
            var at = now();
            Turn(at);
            if (!_windows.TryGetValue(key, out var window))
            {
                _windows[key] = window = new Window();
            }

            if (window.Failures >= limit)
            {
                return RateWindows.RetryAfterSeconds(at);
            }

            if (window.Failures + window.UnderWay < limit)
            {
                window.UnderWay++;
                return null;
            }

            place = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Waiting.Enqueue(place);
        }

        try
        {
            return await place.Task.WaitAsync(patience, time, cancellationToken).ConfigureAwait(false) ? null : RateWindows.RetryAfterSeconds(now());
        }
        catch (TimeoutException)
        {
            // Given up, unless the place came in the same moment.
            return place.TrySetResult(false) || !await place.Task.ConfigureAwait(false) ? RateWindows.RetryAfterSeconds(now()) : null;
        }
        catch (OperationCanceledException)
        {
            if (!place.TrySetResult(false) && await place.Task.ConfigureAwait(false))
            {
                Leave(key, limit, failed: false, now());
            }

            throw;
        }
    }

    /// <summary>Ends an attempt that held a place; true when it is the failure that reaches the limit (the caller records it once).</summary>
    public bool Leave(string key, int limit, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            Turn(now);
            var window = _windows[key]; // a window with an attempt under way is kept when the minute turns
            window.UnderWay--;
            if (failed)
            {
                window.Failures++;
            }

            // While somebody waits an attempt is always under way, so the end of each one moves the queue on, also after the minute turned.
            while (window.Waiting.Count > 0 && (window.Failures >= limit || window.Failures + window.UnderWay < limit))
            {
                if (window.Waiting.Dequeue().TrySetResult(window.Failures < limit) && window.Failures < limit)
                {
                    window.UnderWay++;
                }
            }

            return failed && window.Failures == limit;
        }
    }

    /// <summary>Starts a new minute with a new table: a minute in which very many addresses called leaves no large empty one behind.</summary>
    private void Turn(DateTimeOffset now)
    {
        var minute = RateWindows.Minute(now);
        if (minute == _minute)
        {
            return;
        }

        _minute = minute;
        var next = new Dictionary<string, Window>(StringComparer.Ordinal);
        foreach (var (key, window) in _windows)
        {
            if (window.UnderWay > 0)
            {
                window.Failures = 0;
                next[key] = window;
            }
        }

        _windows = next;
    }
}
