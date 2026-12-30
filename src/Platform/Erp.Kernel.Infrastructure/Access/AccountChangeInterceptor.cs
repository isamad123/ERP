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
/// (S1.94, R-2988) and the last day of the account (S1.94b, R-3111) are changed only by whoever covers every company the account reaches (<see cref="AccountReach"/>). Nobody
/// postpones or removes their own last day, the last tenant administrator who stays gets none, and the limited sign-in of a leaver keeps one. A new or changed e-mail address and time zone must be real
/// ones (G26, B114, <see cref="AccountValueRules"/>). Other fields of the record stay with the permission.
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

        ValuesAreReal(context);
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
        var today = DateOnly.FromDateTime(services.GetRequiredService<IClock>().UtcNow.UtcDateTime);
        foreach (var entry in changed)
        {
            var reach = await AccountReach.OfAsync(tx.Connection!, tx, entry.Entity.Id, today, cancellationToken).ConfigureAwait(false);
            if (!await reach.CoveredByAsync(caller, Update, cancellationToken).ConfigureAwait(false))
            {
                throw new AccessDeniedException(AccountReach.NotCovered);
            }

            if (!Redated(entry))
            {
                continue;
            }

            if (entry.Entity is { AccessLimit: not null, AccessValidTo: null })
            {
                throw new DataValidationException(AccountEnd.LimitNeedsDay, null); // the limited sign-in of a leaver always ends (R-3861); the database refuses it too
            }

            var before = entry.OriginalValues.GetValue<DateOnly?>(nameof(User.AccessValidTo));
            if (entry.Entity.AccessValidTo is { } end && (before is null || end < before))
            {
                if (await TenantAdminGuard.EndsLastAsync(tx.Connection!, tx, entry.Entity.Id, today, cancellationToken).ConfigureAwait(false))
                {
                    throw new DataValidationException(TenantAdminGuard.LastAdmin, null);
                }
            }
            else if (entry.Entity.Id == me)
            {
                throw new AccessDeniedException(AccountEnd.OwnDate);
            }
        }

        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } any)
        {
            ValuesAreReal(any);
        }

        return eventData.Context is { } context && context.ChangeTracker.Entries<User>().Any(e => Renamed(e) || Redated(e))
            ? throw new NotSupportedException("User names and last days are saved asynchronously (SaveChangesAsync), so the caller's right can be asked.")
            : result;
    }

    /// <summary>Only what this save writes anew: a row that holds a wrong value from before can still be read, and its other fields changed.</summary>
    private static void ValuesAreReal(DbContext context)
    {
        foreach (var entry in context.ChangeTracker.Entries<User>().Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            string? New(string property, string now) =>
                entry.State == EntityState.Added || !string.Equals(entry.OriginalValues.GetValue<string>(property), now, StringComparison.Ordinal) ? now : null;
            if (AccountValueRules.Problem(New(nameof(User.Email), entry.Entity.Email), New(nameof(User.TimeZone), entry.Entity.TimeZone)) is { } problem)
            {
                throw new DataValidationException(problem, null);
            }
        }
    }

    private static bool Renamed(EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && !string.Equals(entry.OriginalValues.GetValue<string>(nameof(User.Username)), entry.Entity.Username, StringComparison.Ordinal);

    private static bool Redated(EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && entry.OriginalValues.GetValue<DateOnly?>(nameof(User.AccessValidTo)) != entry.Entity.AccessValidTo;
}
