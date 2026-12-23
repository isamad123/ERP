using System.Collections.Concurrent;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Infrastructure.ControlPlane;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// The lanes of phone writes of this host (S1.76c, R-1812; singleton): per customer a quarter of its connection pool (<c>Tenancy:MaxPoolSizePerTenant</c>, 20: five lanes), so the connections the
/// running writes hold and the ones they still need always fit in the pool, with room for reads. Counted per host, as the pool is.
/// </summary>
public sealed class PhoneWriteLanes(ControlPlaneOptions options) : IPhoneWriteLanes
{
    /// <summary>How long a write waits for its turn before the phone is told to come back (429 with <c>Retry-After</c>; the app keeps the action).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _maxWait = MaxWait;

    /// <summary>Lanes with another wait (tests).</summary>
    internal PhoneWriteLanes(ControlPlaneOptions options, TimeSpan maxWait)
        : this(options) => _maxWait = maxWait;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lanes = new(StringComparer.Ordinal);

    public static int LanesFor(int poolSize) => Math.Max(1, poolSize / 4);

    public async Task<IDisposable?> EnterAsync(string tenantCode, CancellationToken cancellationToken)
    {
        var lanes = _lanes.GetOrAdd(tenantCode, _ => new SemaphoreSlim(LanesFor(options.MaxPoolSizePerTenant)));
        return await lanes.WaitAsync(_maxWait, cancellationToken).ConfigureAwait(false) ? new Lane(lanes) : null;
    }

    private sealed class Lane(SemaphoreSlim lanes) : IDisposable
    {
        private SemaphoreSlim? _lanes = lanes;

        public void Dispose() => Interlocked.Exchange(ref _lanes, null)?.Release();
    }
}
