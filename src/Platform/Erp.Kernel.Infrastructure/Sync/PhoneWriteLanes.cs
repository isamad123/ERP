using System.Collections.Concurrent;
using System.Diagnostics;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Infrastructure.ControlPlane;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// The lanes of phone writes of this host (S1.76c, R-1812; singleton): per customer a quarter of its connection pool (<c>Tenancy:MaxPoolSizePerTenant</c>, 20: five lanes), so the connections the
/// running writes hold and the ones they still need always fit in the pool, with room for reads. Counted per host, as the pool is. Writes that may take long use at most three fifths of the lanes
/// (review S1.76c L4: a virus scanner that hangs never holds up the punches).
/// </summary>
public sealed class PhoneWriteLanes(ControlPlaneOptions options) : IPhoneWriteLanes
{
    /// <summary>How long a write waits for its turn before the phone is told to come back (429 with <c>Retry-After</c>; the app keeps the action).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _maxWait = MaxWait;

    /// <summary>Lanes with another wait (tests).</summary>
    internal PhoneWriteLanes(ControlPlaneOptions options, TimeSpan maxWait)
        : this(options) => _maxWait = maxWait;

    private readonly ConcurrentDictionary<string, Customer> _customers = new(StringComparer.Ordinal);

    /// <summary>One customer's lanes, and how many of them long writes may hold.</summary>
    private sealed class Customer(int lanes)
    {
        public SemaphoreSlim Lanes { get; } = new(lanes);

        public SemaphoreSlim Long { get; } = new(LongLanesFor(lanes));

        public int Waiting;
    }

    public static int LanesFor(int poolSize) => Math.Max(1, poolSize / 4);

    public static int LongLanesFor(int lanes) => Math.Max(1, lanes * 3 / 5);

    /// <summary>How many writes of a customer wait for a lane now (tests).</summary>
    internal int Waiting(string tenantCode) => _customers.TryGetValue(tenantCode, out var customer) ? Volatile.Read(ref customer.Waiting) : 0;

    public async Task<IDisposable?> EnterAsync(string tenantCode, PhoneWriteKind kind, CancellationToken cancellationToken)
    {
        var customer = _customers.GetOrAdd(tenantCode, _ => new Customer(LanesFor(options.MaxPoolSizePerTenant)));
        var began = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref customer.Waiting);
        try
        {
            if (kind == PhoneWriteKind.Command)
            {
                return await customer.Lanes.WaitAsync(_maxWait, cancellationToken).ConfigureAwait(false) ? new Lane(customer.Lanes) : null;
            }

            if (!await customer.Long.WaitAsync(_maxWait, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var share = new Lane(customer.Long);
            try
            {
                var left = _maxWait - Stopwatch.GetElapsedTime(began);
                if (await customer.Lanes.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
                {
                    var lane = new Lane(customer.Lanes, share);
                    share = null;
                    return lane;
                }

                return null;
            }
            finally
            {
                share?.Dispose();
            }
        }
        finally
        {
            Interlocked.Decrement(ref customer.Waiting);
        }
    }

    private sealed class Lane(SemaphoreSlim lanes, Lane? share = null) : IDisposable
    {
        private SemaphoreSlim? _lanes = lanes;

        public void Dispose()
        {
            Interlocked.Exchange(ref _lanes, null)?.Release();
            share?.Dispose();
        }
    }
}
