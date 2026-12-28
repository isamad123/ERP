using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Domain.Identity;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>Disables a user for another module (slice S1.25b): the same steps as the user console's status change to disabled, in one transaction of its own.</summary>
public sealed class UserDisabling(ITenantConnectionProvider database, IClock clock, ICurrentActor actor) : IUserDisabling
{
    public async Task<UserDisableOutcome> DisableAsync(Guid userId, string reason, CancellationToken cancellationToken) =>
        await RunAsync(database, userId, reason, actor.UserId, clock.UtcNow, onlyAfterLastDay: false, cancellationToken).ConfigureAwait(false) ?? UserDisableOutcome.NotFound;

    /// <summary>
    /// Disables an account whose last day is over (S1.94b), as the system: by the daily job, and at the first contact of one of the person's phones, which so receives the erase order at once
    /// (R-3181). Null when the day is not over (any more), which is asked again here under the lock of the account: whoever called reads the account again.
    /// </summary>
    internal static Task<UserDisableOutcome?> AfterLastDayAsync(ITenantConnectionProvider database, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(database, userId, AccountEndJob.Reason, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now, onlyAfterLastDay: true, cancellationToken);

    private static async Task<UserDisableOutcome?> RunAsync(ITenantConnectionProvider database, Guid userId, string reason, Guid by, DateTimeOffset now, bool onlyAfterLastDay, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return UserDisableOutcome.NotFound;
        }

        if (account.Status is UserStatuses.Disabled or UserStatuses.Archived)
        {
            return UserDisableOutcome.AlreadyDisabled;
        }

        if (onlyAfterLastDay && !await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (!UserStatuses.AdminMayChange(account.Status, UserStatuses.Disabled))
        {
            return UserDisableOutcome.NotAllowed;
        }

        var admins = await Access.TenantAdminGuard.CountAsync(connection, tx, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        await IdentityDb.SetStatusAsync(connection, tx, userId, UserStatuses.Disabled, by, now, cancellationToken).ConfigureAwait(false);
        if (await Access.TenantAdminGuard.RemovedLastAsync(connection, tx, admins, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false))
        {
            return UserDisableOutcome.NotAllowed; // the transaction is not committed: the change is rolled back
        }

        // Slice S1.61a: separation revokes every phone with the wipe command, before the other sessions end (so the phones' sessions learn of the wipe, review M3).
        var phoneSessions = await MobileDevices.RevokeAllAsync(connection, tx, userId, "user_" + UserStatuses.Disabled, by, now, cancellationToken).ConfigureAwait(false);
        var revoked = phoneSessions + await IdentityDb.RevokeAllSessionsAsync(connection, tx, userId, "status_" + UserStatuses.Disabled, now, cancellationToken).ConfigureAwait(false);
        await TrustedDevices.RevokeAllAsync(connection, tx, userId, TrustedDevices.SessionsRevoked, by, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.UserStatusChanged, userId, by, now, new { from = account.Status, to = UserStatuses.Disabled, reason, sessions_revoked = revoked }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return UserDisableOutcome.Disabled;
    }
}
