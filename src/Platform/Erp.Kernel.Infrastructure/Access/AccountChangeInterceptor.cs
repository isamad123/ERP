using Erp.BuildingBlocks.Application.Data;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.Generated.Iam;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// What gives an account away or ends it, asked on every EF save, which is how the generated user API and the import write it; nothing is written when refused. The name a person signs in with
/// (S1.94, R-2988) and the last day of the account (S1.94b, R-3111) are changed only by whoever covers every company the account reaches (<see cref="AccountReach"/>). A last day is today or
/// later, nobody postpones or removes their own, and the last tenant administrator who stays gets none. Other fields of the record stay with the permission.
/// </summary>
/// <remarks>Registered after the audit interceptor, which has opened the save's transaction for this audited table.</remarks>
public sealed class AccountChangeInterceptor : SaveChangesInterceptor
{
    private const string Update = "iam.users.update";

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not { } context)
        {
            return result;
        }

        var changed = context.ChangeTracker.Entries<User>().Where(e => Renamed(e) || Redated(e)).ToList();
        if (changed.Count == 0)
        {
            return result;
        }

        var services = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?? throw new InvalidOperationException("The context has no application service provider (register it with AddDbContext).");
        var tx = context.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction ?? throw new InvalidOperationException("A user is saved in the transaction of the change log.");
        var caller = services.GetRequiredService<ICallerAccess>();
        var me = services.GetRequiredService<ICurrentActor>().UserId;
        var now = services.GetRequiredService<IClock>().UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        foreach (var entry in changed)
        {
            var id = entry.Entity.Id;
            if (entry.State == EntityState.Modified)
            {
                var reach = await AccountReach.OfAsync(tx.Connection!, tx, id, today, cancellationToken).ConfigureAwait(false);
                if (!await reach.CoveredByAsync(caller, Update, cancellationToken).ConfigureAwait(false))
                {
                    throw new AccessDeniedException(AccountReach.NotCovered);
                }
            }

            if (Redated(entry) && await DateProblemAsync(tx, entry, me, now, today, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                throw problem == AccountEnd.OwnDate ? new AccessDeniedException(problem) : new DataValidationException(problem, null);
            }
        }

        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        return eventData.Context is { } context && context.ChangeTracker.Entries<User>().Any(e => Renamed(e) || Redated(e))
            ? throw new NotSupportedException("User names and last days are saved asynchronously (SaveChangesAsync), so the caller's right can be asked.")
            : result;
    }

    private static bool Renamed(EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && !string.Equals(entry.OriginalValues.GetValue<string>(nameof(User.Username)), entry.Entity.Username, StringComparison.Ordinal);

    private static bool Redated(EntityEntry<User> entry) =>
        entry.State == EntityState.Added ? entry.Entity.AccessValidTo is not null
            : entry.State == EntityState.Modified && entry.OriginalValues.GetValue<DateOnly?>(nameof(User.AccessValidTo)) != entry.Entity.AccessValidTo;

    private static async Task<string?> DateProblemAsync(NpgsqlTransaction tx, EntityEntry<User> entry, Guid me, DateTimeOffset now, DateOnly today, CancellationToken ct)
    {
        var last = entry.Entity.AccessValidTo;
        if (last < await AccountEnd.TodayAsync(tx.Connection!, tx, now, ct).ConfigureAwait(false))
        {
            return AccountEnd.PastDate; // ending an account at once is the change of its status, which is a right of its own
        }

        if (entry.State == EntityState.Added)
        {
            return null;
        }

        var before = entry.OriginalValues.GetValue<DateOnly?>(nameof(User.AccessValidTo));
        if (last is { } end && (before is null || end < before))
        {
            return await TenantAdminGuard.EndsLastAsync(tx.Connection!, tx, entry.Entity.Id, today, ct).ConfigureAwait(false) ? TenantAdminGuard.LastAdmin : null;
        }

        return entry.Entity.Id == me ? AccountEnd.OwnDate : null;
    }
}
