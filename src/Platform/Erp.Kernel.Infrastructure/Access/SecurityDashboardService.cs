using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The security dashboard (FR-ADM-SEC-01; slice S1.74a, R-1264): counts only, worked out from the records the security reports already use (sign-in attempts,
/// credentials, active authenticators, roles holding a sensitive permission, API client ends, last sign-ins, the licence in force and the security events). Each count
/// matches its existing list (user console, role-usage report, API clients, licence page, security events), so a tile drills to a list with the same people in it.
/// The figures are of the whole customer: the rights are asked for all companies (S1.98).
/// </summary>
public sealed class SecurityDashboardService(ITenantConnectionProvider tenant, IClock clock, ICallerAccess caller, ICurrentLicence licence) : ISecurityDashboard
{
    private const int DefaultInactiveDays = 90;
    private const int DefaultNoticeDays = 14;
    private const int RecentEvents = 20;

    public async Task<SecurityDashboard?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.DashboardRead, null, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var inactiveDays = await AccessDb.SettingIntAsync(c, tx, KernelSettingKeys.IamReportInactiveDays, DefaultInactiveDays, cancellationToken).ConfigureAwait(false);
        var noticeDays = await AccessDb.SettingIntAsync(c, tx, KernelSettingKeys.IamApiClientExpiryNoticeDays, DefaultNoticeDays, cancellationToken).ConfigureAwait(false);
        var failedDay = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.login_attempts where outcome <> 'success' and occurred_at > $1 and occurred_at <= $2", cancellationToken, now.AddDays(-1), now).ConfigureAwait(false);
        var failedWeek = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.login_attempts where outcome <> 'success' and occurred_at > $1 and occurred_at <= $2", cancellationToken, now.AddDays(-7), now).ConfigureAwait(false);
        var locked = await IdentityDb.ScalarAsync<long>(c, tx, """
            select count(*) from iam.users u left join iam.user_credentials cr on cr.user_id = u.id
            where not u.is_deleted and not u.is_system and (u.status = 'locked' or (u.status = 'active' and cr.locked_until > $1))
            """, cancellationToken, now).ConfigureAwait(false);
        var mfa = (await ApiClientService.ReadAsync(c, tx, """
            with active as (
                select u.id, exists (select 1 from iam.mfa_devices m where m.user_id = u.id and m.status = 'active') as has_mfa,
                       (exists (select 1 from iam.user_roles ur join iam.roles r on r.id = ur.role_id and not r.is_deleted and r.is_active
                                join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id and p.is_sensitive
                                where ur.user_id = u.id and ur.valid_from <= $1 and (ur.valid_to is null or ur.valid_to > $1))
                        or exists (select 1 from iam.user_group_members m join iam.user_groups g on g.id = m.group_id and not g.is_deleted
                                   join iam.user_group_roles gr on gr.group_id = g.id join iam.roles r on r.id = gr.role_id and not r.is_deleted and r.is_active
                                   join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id and p.is_sensitive
                                   where m.user_id = u.id and gr.valid_from <= $1 and (gr.valid_to is null or gr.valid_to > $1))) as privileged
                from iam.users u where u.status = 'active' and not u.is_deleted and not u.is_system)
            select count(*), count(*) filter (where has_mfa), count(*) filter (where privileged), count(*) filter (where privileged and not has_mfa) from active
            """, r => new MfaCoverage(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)), cancellationToken, today).ConfigureAwait(false)).Single();
        var keys = await IdentityDb.ScalarAsync<long>(c, tx, """
            select count(*) from iam.api_clients where status = 'active' and not is_deleted and expires_at is not null and expires_at <= $1
            """, cancellationToken, now.AddDays(noticeDays)).ConfigureAwait(false);
        var stale = await IdentityDb.ScalarAsync<long>(c, tx, """
            select count(*) from iam.users where status = 'active' and not is_deleted and not is_system and (last_login_at is null or last_login_at < $1)
            """, cancellationToken, now.AddDays(-inactiveDays)).ConfigureAwait(false);
        IReadOnlyList<SecurityEventLine>? events = null;
        if (await caller.CoversCompanyAsync(AuditPermissions.ViewSecurityEvents, null, cancellationToken).ConfigureAwait(false))
        {
            events = await ApiClientService.ReadAsync(c, tx, """
                select id, occurred_at, event_type, severity, subject from aud.security_events where occurred_at <= $1 order by occurred_at desc, id desc limit $2
                """, r => new SecurityEventLine(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)),
                cancellationToken, now, RecentEvents).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var l = licence.Licence;
        return new SecurityDashboard(now, new SecurityCount(failedDay, failedWeek), locked, mfa, keys, noticeDays, stale, inactiveDays,
            new LicenceTile(l.State, l.Entitlement?.ExpiresAt, l.NextChange, l.NextState), events);
    }
}
