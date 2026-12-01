using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The employee import's check run (slice S1.21b, CR-123): while it is on, the hire takes no numbers from the series, because the numbering service
/// commits on its own short connection (gap-allowed series) and a check run, which is rolled back, would use up numbers the customer then misses.
/// Everything else runs exactly as in a real hire.
/// </summary>
internal static class HrmImportMode
{
    private static readonly AsyncLocal<bool> Dry = new();

    public static bool DryRun => Dry.Value;

    public static IDisposable Checking(bool on)
    {
        var before = Dry.Value;
        Dry.Value = on;
        return new Restore(before);
    }

    /// <summary>A stand-in number of a check run: never stored (the transaction is rolled back).</summary>
    public static string Placeholder(Guid id) => "DRY-" + id.ToString("N")[^16..];

    private sealed class Restore(bool before) : IDisposable
    {
        public void Dispose() => Dry.Value = before;
    }
}

/// <summary>
/// A transaction for a service's own work: its own when the context has none, a savepoint inside the transaction the context was handed (the employee
/// import runs the hire inside the import engine's transaction, CR-123), so a refused hire undoes only itself.
/// </summary>
internal static class HrmTransactions
{
    private static long _counter;

    public static async Task<IDbContextTransaction> BeginAsync(DbContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not { } outer)
        {
            return await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        }

        var name = "hrm_tx_" + Interlocked.Increment(ref _counter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await outer.CreateSavepointAsync(name, ct).ConfigureAwait(false);
        return new Savepoint(outer, name);
    }

    private sealed class Savepoint(IDbContextTransaction outer, string name) : IDbContextTransaction, IInfrastructure<DbTransaction>
    {
        private bool _done;

        public Guid TransactionId => outer.TransactionId;

        public DbTransaction Instance => outer.GetDbTransaction();

        public void Commit() => CommitAsync().GetAwaiter().GetResult();

        public void Rollback() => RollbackAsync().GetAwaiter().GetResult();

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            _done = true;
            await outer.ReleaseSavepointAsync(name, cancellationToken).ConfigureAwait(false);
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            _done = true;
            await outer.RollbackToSavepointAsync(name, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            if (!_done)
            {
                _done = true;
                await outer.RollbackToSavepointAsync(name).ConfigureAwait(false);
            }
        }
    }
}
