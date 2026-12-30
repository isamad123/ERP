using Erp.Kernel.Contracts.Metadata;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>The host's answer to <see cref="IOwnFieldDemand"/> (R-3848): <paramref name="canBeTyped"/> says whether this way in can send own fields.</summary>
public sealed class OwnFieldDemand(Func<bool> canBeTyped) : IOwnFieldDemand
{
    private int _suppressed;

    public bool Demanded => _suppressed == 0 && canBeTyped();

    public IDisposable Suppress()
    {
        _suppressed++;
        return new Restore(this);
    }

    private sealed class Restore(OwnFieldDemand owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                owner._suppressed--;
            }
        }
    }
}
