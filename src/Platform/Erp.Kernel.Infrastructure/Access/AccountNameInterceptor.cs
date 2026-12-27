using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.Generated.Iam;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The name a person signs in with is changed only by whoever covers every company the account reaches (S1.94, R-2988; <see cref="AccountReach"/>): asked on every EF save that changes it, which is
/// how the generated user API and the import do it. Nothing is written when refused. Other fields of the record stay with the permission.
/// </summary>
/// <remarks>Registered after the audit interceptor, which has opened the save's transaction for this audited table.</remarks>
public sealed class AccountNameInterceptor : SaveChangesInterceptor
{
    private const string Update = "iam.users.update";

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not { } context)
        {
            return result;
        }

        var renamed = context.ChangeTracker.Entries<User>().Where(Renamed).Select(e => e.Entity.Id).ToList();
        if (renamed.Count == 0)
        {
            return result;
        }

        var services = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?? throw new InvalidOperationException("The context has no application service provider (register it with AddDbContext).");
        var tx = context.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction ?? throw new InvalidOperationException("A user is saved in the transaction of the change log.");
        var caller = services.GetRequiredService<ICallerAccess>();
        var today = DateOnly.FromDateTime(services.GetRequiredService<IClock>().UtcNow.UtcDateTime);
        foreach (var id in renamed)
        {
            var reach = await AccountReach.OfAsync(tx.Connection!, tx, id, today, cancellationToken).ConfigureAwait(false);
            if (!await reach.CoveredByAsync(caller, Update, cancellationToken).ConfigureAwait(false))
            {
                throw new AccessDeniedException(AccountReach.NotCovered);
            }
        }

        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        return eventData.Context is { } context && context.ChangeTracker.Entries<User>().Any(Renamed)
            ? throw new NotSupportedException("User names are saved asynchronously (SaveChangesAsync), so the caller's right can be asked.")
            : result;
    }

    private static bool Renamed(EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && !string.Equals(entry.OriginalValues.GetValue<string>(nameof(User.Username)), entry.Entity.Username, StringComparison.Ordinal);
}
