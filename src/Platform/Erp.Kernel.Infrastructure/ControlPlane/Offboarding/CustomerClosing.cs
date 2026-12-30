using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>
/// The customer's own side of their leaving (slice G19, R-3374): their administrator sees the closing on the page of the copy and says that the copy was received or is not wanted. Written with the API host's
/// narrow control-plane login, which may change only these columns; a statement ends a deletion that was asked for or approved on another one.
/// </summary>
public sealed class CustomerClosing(ControlPlaneOptions api, int? legalKeepDays, ITenantConnectionProvider tenant, ITenantContext context, ICurrentActor actor, IPermissionChecker permissions, ICallerAccess access, IClock clock)
    : ICustomerClosing
{
    public async Task<PortableClosing> GetAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var cp = await PlatformDb.OpenAsync(api, cancellationToken).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(cp, null, context.TenantCode, cancellationToken).ConfigureAwait(false) is not { Closing: { Status: OffboardingStatuses.Closed or OffboardingStatuses.Deleting } closing })
        {
            return PortableClosing.Open;
        }

        return new PortableClosing(true, closing.ClosedAt, OffboardingRules.FirstDay(closing.ClosedAt, legalKeepDays ?? OffboardingRules.FloorDays, closing.AgreedUntil), closing.CopyState, closing.CopyBy, closing.CopyAt,
            await ReceivableAsync(closing.ClosedAt, cancellationToken).ConfigureAwait(false), closing.Status == OffboardingStatuses.Closed);
    }

    /// <summary>Copies whose data was read after the closing (nothing can have been added since) and of which every part was downloaded; the change log of the customer says so.</summary>
    private async Task<IReadOnlyList<Guid>> ReceivableAsync(DateTimeOffset closedAt, CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        return await Access.ApiClientService.ReadAsync(c, null, """
            select e.id from itg.portable_exports e
            where e.status in ('done', 'expired') and (e.manifest ->> 'takenAt')::timestamptz >= $1 and e.parts is not null
              and jsonb_array_length(e.parts) = (select count(distinct s.details ->> 'part') from aud.security_events s
                where s.event_type = $2 and s.occurred_at >= $1 and s.details ->> 'export_id' = e.id::text)
            order by e.finished_at desc
            """, r => r.GetGuid(0), ct, closedAt, PortableExportCodes.Downloaded).ConfigureAwait(false);
    }

    public async Task<PortableClosing> ReceivedAsync(Guid exportId, bool leftOutRead, CancellationToken cancellationToken)
    {
        var now = await GetAsync(cancellationToken).ConfigureAwait(false);
        if (now is { Closed: true, CanState: true } && (!leftOutRead || !now.Receivable.Contains(exportId)))
        {
            throw new PortableExportException(leftOutRead ? "errors.portable_export.not_received" : "errors.portable_export.read_left_out", 409);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var manifest = await IdentityDb.ScalarAsync<string>(c, null, "select manifest_sha256 from itg.portable_exports where id = $1", cancellationToken, exportId).ConfigureAwait(false);
        return await StateAsync(CopyStatements.Received, null, exportId, manifest, cancellationToken).ConfigureAwait(false);
    }

    public Task<PortableClosing> DeclinedAsync(string? reason, CancellationToken cancellationToken) =>
        reason?.Trim() is { Length: >= 5 and <= 500 } words ? StateAsync(CopyStatements.Declined, words, null, null, cancellationToken) : throw new PortableExportException("errors.portable_export.reason_required", 400);

    private async Task<PortableClosing> StateAsync(string state, string? words, Guid? exportId, string? manifest, CancellationToken ct)
    {
        await RequireAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        var name = await IdentityDb.ScalarAsync<string>(c, null, "select username from iam.users where id = $1", ct, actor.UserId).ConfigureAwait(false);
        await using (var cp = await PlatformDb.OpenAsync(api, ct).ConfigureAwait(false))
        await using (var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var tenantId = await PlatformDb.ScalarAsync<Guid?>(cp, tx, "select id from cp.tenants where code = $1", ct, context.TenantCode).ConfigureAwait(false);
            // The row's lock is what the begin of a deletion takes first: either this statement is seen there, or the deletion has begun and nothing is changed here.
            var changed = await PlatformDb.ExecuteAsync(cp, tx, """
                update cp.tenant_offboardings set copy_state = $2, copy_stated_via = 'customer', copy_stated_by = $3, copy_statement = $4, copy_stated_at = $5, copy_export_id = $6, copy_manifest_sha256 = $7,
                    updated_at = $5, updated_by = $8, row_version = row_version + 1
                where tenant_id = $1 and status = 'closed'
                """, ct, tenantId, state, name, words, now, exportId, manifest, actor.UserId).ConfigureAwait(false);
            if (changed != 1)
            {
                throw new PortableExportException("errors.portable_export.not_closed", 409);
            }

            await OffboardingStore.VoidDeletionAsync(cp, tx, tenantId!.Value, "copy_statement", actor.UserId, now, ct).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(cp, tx, clock, null, "customer.copy_statement", tenantId, new { code = context.TenantCode, state, by = name, statement = words, export = exportId }, PlatformAudit.Success, null, null, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, state == CopyStatements.Received ? PortableExportCodes.Received : PortableExportCodes.Declined, actor.UserId.ToString(), PortableExportCodes.Table,
                Severities.Warning, new JsonObject { ["export_id"] = exportId?.ToString(), ["reason"] = words }, actor.UserId), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return await GetAsync(ct).ConfigureAwait(false);
    }

    private async Task RequireAsync(CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PortableExportPermissions.Manage, ct).ConfigureAwait(false) || !await access.CoversCompanyAsync(PortableExportPermissions.Manage, null, ct).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.access.forbidden", 403);
        }
    }
}
