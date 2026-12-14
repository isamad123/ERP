using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using DeviceAccess = Erp.Kernel.Application.Generated.Iam.DeviceAccess;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;
using Erp.Kernel.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// Sync health of the bound customer (contract <see cref="ISyncHealth"/>; slice S1.61b Build item 11; FR-KRN-SYN-08): over the last <c>itg.sync.health_stale_days</c>,
/// the receipts by outcome and the most frequent refusal codes; the phones behind (no sync in that time), not seen, with unconfirmed wipes; uploads open and expired;
/// push messages waiting and failed and tokens ended by the provider; and the phones with a problem, worst first (at most 100). Names of people come with the
/// phone; no token, installation identifier or action content is read. Permission: the job centre's read permission for the counts; the phones (which name people)
/// only with <c>iam.devices.read</c> and within its data scope, as the administrators' phone list (review S1.61b M2).
/// </summary>
public sealed class SyncHealthService(ITenantConnectionProvider database, KernelDbContext db, IDataScopeFilter scopes, IPermissionChecker permissions, ISettings settings, IClock clock)
    : ISyncHealth
{
    public async Task<SyncHealthView> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SyncCodes.HealthPermission, cancellationToken).ConfigureAwait(false))
        {
            throw new SyncRequestException(403, "errors.access.forbidden");
        }

        var v = (await settings.GetAsync(KernelSettingKeys.ItgSyncHealthStaleDays, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
        var days = v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : 7;
        var now = clock.UtcNow;
        var since = now.AddDays(-days);
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var outcomes = (await NotificationConsumer.ReadAsync(c, null, "select outcome, count(*)::int from itg.client_actions where received_at >= $1 group by outcome order by outcome",
            r => (r.GetString(0), r.GetInt32(1)), cancellationToken, since).ConfigureAwait(false)).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        var errors = await NotificationConsumer.ReadAsync(c, null, """
            select error_code, count(*)::int from itg.client_actions where received_at >= $1 and error_code is not null group by error_code order by count(*) desc, error_code limit 10
            """, r => new SyncHealthError(r.GetString(0), r.GetInt32(1)), cancellationToken, since).ConfigureAwait(false);
        var counts = (await NotificationConsumer.ReadAsync(c, null, """
            select
              (select count(*)::int from iam.devices where trust_state in ('pending', 'trusted') and last_seen_at >= $1 and (last_sync_at is null or last_sync_at < $1)),
              (select count(*)::int from iam.devices where trust_state in ('pending', 'trusted') and last_seen_at < $1),
              (select count(*)::int from iam.devices where trust_state = 'revoked' and wipe_requested_at is not null and wipe_confirmed_at is null),
              (select count(*)::int from itg.upload_sessions where status = 'open'),
              (select count(*)::int from itg.upload_sessions where status = 'expired' and updated_at >= $1),
              (select count(*)::int from ntf.outbound_messages where channel = 'push' and status = 'queued'),
              (select count(*)::int from ntf.outbound_messages where channel = 'push' and status in ('failed', 'dead') and updated_at >= $1),
              (select count(*)::int from ntf.push_tokens where status = 'invalid' and ended_at >= $1)
            """, r => new[] { r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7) }, cancellationToken, since).ConfigureAwait(false))[0];
        var details = await permissions.HasPermissionAsync(DevicePermissions.Read, cancellationToken).ConfigureAwait(false);
        var visible = details
            ? await (await scopes.ApplyAsync(db.Set<Domain.Generated.Iam.Device>().AsNoTracking(), DeviceAccess.Scope, "read", null, cancellationToken).ConfigureAwait(false))
                .Select(d => d.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false)
            : [];
        var devices = visible.Length == 0 ? [] : await NotificationConsumer.ReadAsync(c, null, """
            with a as (
                select device_id, count(*) filter (where outcome = 'rejected')::int as rejected, count(*) filter (where outcome = 'conflict')::int as conflicts
                from itg.client_actions where received_at >= $1 group by device_id)
            select d.id, d.user_id, u.display_name, d.platform, d.app_version, d.trust_state, d.last_seen_at, d.last_sync_at, d.clock_skew_seconds,
                   coalesce(a.rejected, 0), coalesce(a.conflicts, 0),
                   case when d.trust_state = 'revoked' then 'wipe_unconfirmed'
                        when d.last_seen_at < $1 then 'not_seen'
                        when d.last_sync_at is null or d.last_sync_at < $1 then 'behind'
                        when coalesce(a.conflicts, 0) > 0 then 'conflicts'
                        when coalesce(a.rejected, 0) > 0 then 'rejected'
                        else 'clock' end
            from iam.devices d join iam.users u on u.id = d.user_id left join a on a.device_id = d.id
            where d.id = any($3) and ((d.trust_state = 'revoked' and d.wipe_requested_at is not null and d.wipe_confirmed_at is null)
               or (d.trust_state in ('pending', 'trusted') and (d.last_seen_at < $1 or d.last_sync_at is null or d.last_sync_at < $1 or coalesce(a.rejected, 0) > 0
                   or coalesce(a.conflicts, 0) > 0 or abs(coalesce(d.clock_skew_seconds, 0)) > $2)))
            order by coalesce(a.rejected, 0) + coalesce(a.conflicts, 0) desc, d.last_seen_at, d.id
            limit 100
            """, r => new SyncHealthDevice(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetString(11)),
            cancellationToken, since, await SkewAsync(cancellationToken).ConfigureAwait(false), visible).ConfigureAwait(false);
        return new SyncHealthView(since, days, outcomes, outcomes.GetValueOrDefault("rejected"), outcomes.GetValueOrDefault("conflict"), outcomes.GetValueOrDefault("in_review"),
            counts[0], counts[1], counts[2], counts[3], counts[4], counts[5], counts[6], counts[7], devices, errors, details);
    }

    private async Task<int> SkewAsync(CancellationToken ct)
    {
        var v = (await settings.GetAsync(KernelSettingKeys.ItgSyncClockSkewFlagSeconds, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : 300;
    }
}

/// <summary>
/// The daily job <see cref="SyncCodes.PurgeJob"/> (slice S1.61b Build item 7; R-712): receipts older than the backdating window plus <c>itg.sync.receipt_margin_hours</c>
/// are removed as whole rows (a retry that old is refused by the window anyway, so it can never act twice).
/// </summary>
public sealed class ClientActionPurgeJob : IJobHandler
{
    public string Code => SyncCodes.PurgeJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var settings = sp.GetRequiredService<ISettings>();
        async Task<int> IntAsync(string key, int fallback)
        {
            var v = (await settings.GetAsync(key, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
            return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : fallback;
        }

        var hours = await IntAsync(KernelSettingKeys.ItgMobileBackdatingHours, 72).ConfigureAwait(false) + await IntAsync(KernelSettingKeys.ItgSyncReceiptMarginHours, 24).ConfigureAwait(false);
        var cutoff = sp.GetRequiredService<IClock>().UtcNow.AddHours(-hours);
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var removed = await IdentityDb.ExecuteAsync(c, null, "delete from itg.client_actions where received_at < $1", cancellationToken, cutoff).ConfigureAwait(false);
        await job.LogAsync("info", $"{removed} receipt(s) older than {hours} hours removed.", cancellationToken).ConfigureAwait(false);
    }
}
