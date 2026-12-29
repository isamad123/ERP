using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Domain.Identity;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The per-request check of a browser's session (S1.94b; slice X2, R-3342): one read of the person's row and the session's by their keys. A lock, a disabling, an end of the session or a date
/// set to the past counts at the next request, not when the access token runs out.
/// The time zone comes from the host's settings cache.
/// </summary>
public sealed class AccountRequestChecker(ITenantConnectionProvider database, ISettings settings, IClock clock) : IAccountRequestChecker
{
    public async Task<bool> HasEndedAsync(Guid userId, Guid? sessionId, CancellationToken cancellationToken)
    {
        bool ended;
        DateOnly? last;
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            await using var command = IdentityDb.Command(c, null, $"""
                select {ClosedSql("u")} or ($2::uuid is not null and not exists (select 1 from iam.sessions s where s.id = $2 and s.user_id = u.id and s.revoked_at is null)), u.access_valid_to
                from iam.users u where u.id = $1
                """, userId, sessionId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return sessionId is not null;
            }

            ended = reader.GetBoolean(0);
            last = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateOnly>(1);
        }

        return ended || last is { } day && day < await TodayAsync(settings, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The SQL test "this account was locked, disabled, archived or deleted"; the automatic lock after wrong passwords is another thing (it shuts the sign-in, not the person at work).</summary>
    internal static string ClosedSql(string user) => $"({user}.is_deleted or {user}.status in ('{UserStatuses.Locked}', '{UserStatuses.Disabled}', '{UserStatuses.Archived}'))";

    internal static async Task<DateOnly> TodayAsync(ISettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var zone = (await settings.GetAsync(KernelSettingKeys.OrgTimeZone, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return LicenceStates.Today(now, LicenceStates.Zone(zone.ValueKind == JsonValueKind.String ? zone.GetString() : null));
    }
}
