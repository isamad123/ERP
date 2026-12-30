using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Domain.Identity;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The sign-in of a person who left (gap part G24, R-3861 to R-3864): <c>iam.users.access_limit</c> beside the last day of the account (S1.94b, <see cref="AccountEnd"/>). Limiting ends every session,
/// remembered browser and phone as disabling does; the person signs in again in a browser. What the limit means is decided in three places, each closed by default: the gate in front of every address
/// (<c>LeaverAccessGate</c>), the access engine (<see cref="Access.AccessSnapshot"/>) and <see cref="AccountEnd.OpenSql"/> for whoever waits for, asks or tells people.
/// </summary>
public sealed class LeaverAccess(ITenantConnectionProvider database, IClock clock, ICurrentActor actor) : ILeaverAccess, ILeaverRequestChecker
{
    /// <summary>The one value of <c>iam.users.access_limit</c>.</summary>
    internal const string Leaver = "leaver";

    public async Task<LeaverAccessOutcome> LimitAsync(Guid userId, DateOnly until, string reason, CancellationToken cancellationToken)
    {
        var (now, by) = (clock.UtcNow, actor.UserId);
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return LeaverAccessOutcome.NotFound;
        }

        if (account.Status is UserStatuses.Disabled or UserStatuses.Archived)
        {
            return LeaverAccessOutcome.AlreadyDisabled;
        }

        if (await LimitedAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false))
        {
            // Another exit of the same person that gives a later day moves the end (R-3912); an earlier one changes nothing.
            if (account.Status is UserStatuses.Active or UserStatuses.Locked && account.AccessValidTo < until)
            {
                await IdentityDb.ExecuteAsync(connection, tx, "update iam.users set access_valid_to = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", cancellationToken, userId, until, now, by).ConfigureAwait(false);
                await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.AccessLimited, userId, by, now, new { limit = Leaver, until, reason, sessions_revoked = 0 }, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return LeaverAccessOutcome.AlreadyLimited;
        }

        var last = account.AccessValidTo is { } earlier && earlier < until ? earlier : until;
        if (account.Status is not (UserStatuses.Active or UserStatuses.Locked) || last < await AccountEnd.TodayAsync(connection, tx, now, cancellationToken).ConfigureAwait(false))
        {
            return LeaverAccessOutcome.NotOpen;
        }

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var admins = await Access.TenantAdminGuard.CountAsync(connection, tx, today, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(connection, tx, "update iam.users set access_limit = $2, access_valid_to = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1",
            cancellationToken, userId, Leaver, last, now, by).ConfigureAwait(false);
        if (await Access.TenantAdminGuard.RemovedLastAsync(connection, tx, admins, today, cancellationToken).ConfigureAwait(false))
        {
            return LeaverAccessOutcome.NotAllowed; // the transaction is not committed: the change is rolled back
        }

        // The phones first, so that they are told to erase (S1.61a, as in UserDisabling).
        var phones = await MobileDevices.RevokeAllAsync(connection, tx, userId, "user_" + Leaver, by, now, cancellationToken).ConfigureAwait(false);
        var revoked = phones + await IdentityDb.RevokeAllSessionsAsync(connection, tx, userId, "access_" + Leaver, now, cancellationToken).ConfigureAwait(false);
        await TrustedDevices.RevokeAllAsync(connection, tx, userId, TrustedDevices.SessionsRevoked, by, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.AccessLimited, userId, by, now, new { limit = Leaver, until = last, reason, sessions_revoked = revoked }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return LeaverAccessOutcome.Limited;
    }

    public async Task<LeaverAccessState?> StateAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var today = await AccountEnd.TodayAsync(connection, null, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(connection, null, $"select u.access_valid_to, {AccountEnd.DaySql("u", "$2")} and u.status in ('active', 'locked') from iam.users u where u.id = $1 and u.access_limit = $3 and not u.is_deleted", userId, today, Leaver);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? new LeaverAccessState(reader.IsDBNull(0) ? null : reader.GetFieldValue<DateOnly>(0), reader.GetBoolean(1)) : null;
    }

    /// <summary>
    /// Read fresh at every request (R-3861): a limit and its end count from the next request, on every host, also for a token issued before. Nobody else pays more than the look at their own row.
    /// </summary>
    public async Task<LeaverRequest> CheckAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using (var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            if (!await LimitedAsync(connection, null, userId, cancellationToken).ConfigureAwait(false))
            {
                return LeaverRequest.None;
            }
        }

        return await StateAsync(userId, cancellationToken).ConfigureAwait(false) is { Open: true } ? LeaverRequest.Limited : LeaverRequest.Ended;
    }

    internal static async Task<bool> LimitedAsync(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction? tx, Guid userId, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.users where id = $1 and access_limit is not null)", ct, userId).ConfigureAwait(false);
}
