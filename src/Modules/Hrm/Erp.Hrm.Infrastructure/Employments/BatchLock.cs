using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Holds one batch (a bulk update or a restructure) while it is applied, rolled back or published (review S1.73a L1): a session advisory lock on the HR context's connection, kept
/// open until disposed, so two simultaneous calls never work on the same batch; the second answers 409 <c>errors.data.concurrency</c> instead of failing half way. The pattern of
/// <c>PrivacyCompletion.LockAsync</c> (review S1.53a finding 6). Null when someone else holds it.
/// </summary>
internal static class BatchLock
{
    public const string Busy = "errors.data.concurrency";

    public static async Task<IAsyncDisposable?> TakeAsync(HrmDbContext db, string kind, Guid id, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var key = kind + ":" + id.ToString("N");
        var taken = await db.Database.SqlQuery<bool>($"select pg_try_advisory_lock(hashtextextended({key}, 0)) as \"Value\"").SingleAsync(ct).ConfigureAwait(false);
        if (!taken)
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            return null;
        }

        return new Held(db, key);
    }

    private sealed class Held(HrmDbContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await db.Database.SqlQuery<bool>($"select pg_advisory_unlock(hashtextextended({key}, 0)) as \"Value\"").SingleAsync().ConfigureAwait(false);
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
