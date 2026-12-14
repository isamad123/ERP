using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Support;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The customer's side of support grants (slice S1.63b, Build item 10; FR-ADM-SEC-09): its administrators list the vendor's requests and grants, approve or reject
/// a request and revoke a grant at any time. The decision is written to the customer's copy and to the control plane in the same call (the control plane decides
/// every request under the grant). An approval checks the control plane's signed instruction first and is refused to a person whose sign-in address is the
/// vendor person's own (nobody approves their own request, FR-XM-32 by analogy). Every decision is an audited event of the customer.
/// </summary>
public sealed class SupportGrantTenantService(ITenantContext tenantContext, ITenantConnectionProvider tenant, ICurrentActor actor, IClock clock, ControlPlaneOptions controlPlane,
    TokenSigningKeys consoleKeys, IPermissionChecker permissions) : ISupportGrants
{
    public async Task<IReadOnlyList<SupportGrantView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await ReadAsync(c, null, Select + " order by m.requested_at desc limit 200", cancellationToken).ConfigureAwait(false);

        // Review M3 (R-763): the control plane decides; where the customer's copy is behind (a commit after the control plane's failed, a vendor's withdrawal
        // while this database was unreachable) the list shows the control plane's state, so an open grant is always shown open and can be revoked.
        var states = new Dictionary<Guid, (string Status, DateTimeOffset? ExpiresAt)>();
        if (rows.Count > 0 && tenantContext is TenantContext { IsResolved: true } bound)
        {
            await using var cp = new NpgsqlConnection(controlPlane.ConnectionString);
            await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL text
            await using var command = new NpgsqlCommand("select id, status, expires_at from cp.support_grants where id = any($1) and tenant_database_id = $2", cp);
#pragma warning restore CA2100
            command.Parameters.Add(new NpgsqlParameter { Value = rows.Select(r => r.GrantRef).ToArray() });
            command.Parameters.Add(new NpgsqlParameter { Value = bound.Tenant.TenantDatabaseId });
            await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                states[r.GetGuid(0)] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2));
            }
        }

        var list = new List<SupportGrantView>();
        foreach (var row in rows)
        {
            list.Add(await ViewAsync(states.TryGetValue(row.GrantRef, out var state) && state.Status != row.Status && row.Status != "expired"
                ? row with { Status = state.Status, ExpiresAt = state.ExpiresAt ?? row.ExpiresAt } : row).ConfigureAwait(false));
        }

        return list;
    }

    public Task<SupportGrantResult> ApproveAsync(Guid id, string? note, CancellationToken cancellationToken) => DecideAsync(id, "approve", note, cancellationToken);

    public Task<SupportGrantResult> RejectAsync(Guid id, string? note, CancellationToken cancellationToken) => DecideAsync(id, "reject", note, cancellationToken);

    public Task<SupportGrantResult> RevokeAsync(Guid id, string? note, CancellationToken cancellationToken) => DecideAsync(id, "revoke", note, cancellationToken);

    private async Task<SupportGrantResult> DecideAsync(Guid id, string decision, string? note, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(SupportGrantPermissions.Decide, ct).ConfigureAwait(false))
        {
            return new SupportGrantResult(false, Error: "errors.access.forbidden");
        }

        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note is { Length: > 500 })
        {
            return new SupportGrantResult(false, Error: SupportGrantCodes.ErrorState);
        }

        var now = clock.UtcNow;
        var me = actor.UserId;
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = (await ReadAsync(c, tx, Select + " where m.id = $1 for update of m", ct, id).ConfigureAwait(false)).FirstOrDefault();
        if (row is null)
        {
            return new SupportGrantResult(false, NotFound: true);
        }

        var allowed = decision switch
        {
            "approve" or "reject" => row.Status == "requested",
            _ => row.Status is "approved" or "requested" or "withdrawn" or "rejected", // a revoke asks the control plane (review M3)
        };
        if (!allowed)
        {
            return new SupportGrantResult(false, Error: SupportGrantCodes.ErrorState);
        }

        if (decision == "approve")
        {
            if (!await VerifiedAsync(row).ConfigureAwait(false))
            {
                return new SupportGrantResult(false, Error: SupportGrantCodes.ErrorInstruction);
            }

            var myEmail = await IdentityDb.ScalarAsync<string>(c, tx, "select lower(email) from iam.users where id = $1", ct, me).ConfigureAwait(false);
            if (myEmail is not null && string.Equals(myEmail, await VendorEmailAsync(row.VendorRef, ct).ConfigureAwait(false), StringComparison.Ordinal))
            {
                return new SupportGrantResult(false, Error: SupportGrantCodes.ErrorOwnRequest);
            }
        }

        var status = decision switch { "approve" => "approved", "reject" => "rejected", _ => row.Status == "approved" ? "revoked" : "rejected" };
        DateTimeOffset? expires = status == "approved" ? now.AddMinutes(row.Minutes) : row.ExpiresAt;

        // The control plane first: it decides every request under the grant. Only a row still in the state the copy shows is changed.
        await using (var cp = new NpgsqlConnection(controlPlane.ConnectionString))
        {
            await cp.OpenAsync(ct).ConfigureAwait(false);
            var database = ((TenantContext)tenantContext).Tenant.TenantDatabaseId;
            int changed;
            if (decision == "revoke")
            {
                // Review M3 (R-763): a revoke follows the control plane's state, whatever the customer's copy shows (a copy that missed an approval still revokes).
                var ended = await IdentityDb.ScalarAsync<string>(cp, null, """
                    update cp.support_grants set status = case when status = 'approved' then 'revoked' else 'rejected' end,
                        revoked_at = case when status = 'approved' then $3 else revoked_at end, revoked_by = case when status = 'approved' then 'tenant:' || $2 else revoked_by end,
                        decided_by_tenant_user = case when status = 'requested' then $2 else decided_by_tenant_user end, decided_at = case when status = 'requested' then $3 else decided_at end,
                        decision_note = coalesce($4, decision_note), updated_at = $3, updated_by = platform_user_id, row_version = row_version + 1
                    where id = $1 and status in ('requested', 'approved') and tenant_database_id = $5
                    returning status
                    """, ct, row.GrantRef, me.ToString(), now, note, database).ConfigureAwait(false);
                changed = ended is null ? 0 : 1;
                status = ended ?? status;
            }
            else
            {
                changed = status switch
                {
                    // Review L5: the control-plane row must still say what the customer approved (areas and length), not only be in the requested state.
                    "approved" => await IdentityDb.ExecuteAsync(cp, null, """
                        update cp.support_grants set status = 'approved', decided_by_tenant_user = $2, decided_at = $3, decision_note = $4, expires_at = $5,
                            updated_at = $3, updated_by = platform_user_id, row_version = row_version + 1
                        where id = $1 and status = 'requested' and tenant_database_id = $6 and scope -> 'areas' = $7::jsonb and duration_minutes = $8
                        """, ct, row.GrantRef, me.ToString(), now, note, expires!.Value, database, System.Text.Json.JsonSerializer.Serialize(row.Areas), row.Minutes).ConfigureAwait(false),
                    _ => await IdentityDb.ExecuteAsync(cp, null, """
                        update cp.support_grants set status = 'rejected', decided_by_tenant_user = $2, decided_at = $3, decision_note = $4,
                            updated_at = $3, updated_by = platform_user_id, row_version = row_version + 1
                        where id = $1 and status = 'requested' and tenant_database_id = $5
                        """, ct, row.GrantRef, me.ToString(), now, note, database).ConfigureAwait(false),
                };
            }

            if (changed == 0)
            {
                return new SupportGrantResult(false, Error: SupportGrantCodes.ErrorState);
            }
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.support_grant_mirrors set status = $2,
                decided_by = case when $2 in ('approved', 'rejected') then $3 else decided_by end,
                decided_at = case when $2 in ('approved', 'rejected') then $4 else decided_at end,
                decision_note = coalesce($5, decision_note), expires_at = $6,
                revoked_at = case when $2 = 'revoked' then $4 else revoked_at end, revoked_by = case when $2 = 'revoked' then $3 else revoked_by end,
                updated_at = $4, updated_by = $3, row_version = row_version + 1
            where id = $1
            """, ct, id, status, me, now, note, expires).ConfigureAwait(false);
        if (status == "approved")
        {
            var recipients = await DeviceWipeReminderJob.HoldersAsync(c, tx, SupportGrantPermissions.Decide, DateOnly.FromDateTime(now.UtcDateTime), ct).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(c, tx, SupportGrantCodes.EventApproved, row.GrantRef, me, now,
                new { recipients, grant_id = row.GrantRef, vendor = row.VendorName, until = expires!.Value.ToString("u", System.Globalization.CultureInfo.InvariantCulture) }, ct, "iam.support_grant").ConfigureAwait(false);
        }
        else
        {
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, "support.grant." + status, me.ToString(), row.GrantRef.ToString(), Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["vendor"] = row.VendorName }, me), ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        await using var after = await OpenAsync(ct).ConfigureAwait(false);
        var fresh = (await ReadAsync(after, null, Select + " where m.id = $1", ct, id).ConfigureAwait(false)).Single();
        return new SupportGrantResult(true, Grant: await ViewAsync(fresh).ConfigureAwait(false));
    }

    private async Task<string?> VendorEmailAsync(string vendorRef, CancellationToken ct)
    {
        if (!Guid.TryParse(vendorRef, out var platformUser))
        {
            return null;
        }

        await using var cp = new NpgsqlConnection(controlPlane.ConnectionString);
        await cp.OpenAsync(ct).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<string>(cp, null, "select lower(email) from cp.platform_users where id = $1", ct, platformUser).ConfigureAwait(false);
    }

    private Task<bool> VerifiedAsync(Row row) =>
        SupportInstructions.VerifyAsync(consoleKeys, row.Instruction, tenantContext.TenantCode, row.GrantRef, row.VendorRef, row.Areas, row.Reason, row.Minutes);

    private async Task<SupportGrantView> ViewAsync(Row row) => new(
        row.Id, row.GrantRef, row.VendorName, row.Areas, row.Reason, row.Minutes, row.RequestedAt,
        row.Status == "approved" && row.ExpiresAt is { } end && end <= clock.UtcNow ? "expired" : row.Status, row.DecidedBy, row.DecidedByName, row.DecidedAt, row.Note,
        row.ExpiresAt, row.RevokedAt, row.LastUsedAt, await VerifiedAsync(row).ConfigureAwait(false));

    private sealed record Row(
        Guid Id, Guid GrantRef, string VendorRef, string VendorName, IReadOnlyList<string> Areas, string Reason, int Minutes, DateTimeOffset RequestedAt, string Instruction, string Status,
        Guid? DecidedBy, string? DecidedByName, DateTimeOffset? DecidedAt, string? Note, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt);

    private const string Select = """
        select m.id, m.grant_ref, m.platform_user_ref, m.platform_user_name, m.scope::text, m.reason, m.duration_minutes, m.requested_at, m.instruction, m.status,
               m.decided_by, u.display_name, m.decided_at, m.decision_note, m.expires_at, m.revoked_at, m.last_used_at
        from iam.support_grant_mirrors m left join iam.users u on u.id = m.decided_by
        """;

    private static async Task<List<Row>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params object?[] values)
    {
        var rows = new List<Row>();
#pragma warning disable CA2100 // constant SQL text; values are parameters
        await using var command = new NpgsqlCommand(sql, c, tx);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new Row(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), SupportGrantService.Areas(r.GetString(4)), r.GetString(5), r.GetInt32(6),
                r.GetFieldValue<DateTimeOffset>(7), r.GetString(8), r.GetString(9), r.IsDBNull(10) ? null : r.GetGuid(10), r.IsDBNull(11) ? null : r.GetString(11),
                r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12), r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14),
                r.IsDBNull(15) ? null : r.GetFieldValue<DateTimeOffset>(15), r.IsDBNull(16) ? null : r.GetFieldValue<DateTimeOffset>(16)));
        }

        return rows;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct) =>
        (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
}

/// <summary>
/// What the support gate asks on every request under a grant (slice S1.63b, Build items 10 and 11): the grant as the control plane has it now (approved, not
/// revoked, not past its end on the injected clock, for exactly this customer database, the vendor person still active); the read permissions of its areas
/// (never a sensitive one); and the record of each use in the customer's audit and the platform audit (method, path and answer; never a value).
/// </summary>
public sealed class SupportGrantRuntime(ITenantContext tenantContext, ITenantConnectionProvider tenant, IClock clock, ControlPlaneOptions controlPlane, IEnumerable<SupportReadable> readable) : ISupportGrantRuntime
{
    /// <summary>Modules of the <c>configuration</c> area (the kernel's settings, organisation, workflows, templates, notifications, reference lists, jobs, imports).</summary>
    public static readonly IReadOnlyList<string> ConfigurationModules = ["cfg", "doc", "itg", "job", "ntf", "org", "ref", "wf"];

    public async Task<SupportGrantCheck?> CheckAsync(Guid grantId, CancellationToken cancellationToken)
    {
        if (tenantContext is not TenantContext { IsResolved: true } bound)
        {
            return null;
        }

        await using var cp = new NpgsqlConnection(controlPlane.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL text
        await using var command = new NpgsqlCommand("""
            select g.id, g.platform_user_id, u.display_name, g.scope::text, g.expires_at
            from cp.support_grants g join cp.platform_users u on u.id = g.platform_user_id
            where g.id = $1 and g.tenant_database_id = $2 and g.status = 'approved' and g.revoked_at is null and g.expires_at > $3
              and u.status = 'active' and not u.is_deleted
            """, cp);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = grantId });
        command.Parameters.Add(new NpgsqlParameter { Value = bound.Tenant.TenantDatabaseId });
        command.Parameters.Add(new NpgsqlParameter { Value = clock.UtcNow });
        await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new SupportGrantCheck(r.GetGuid(0), r.GetGuid(1), r.GetString(2), SupportGrantService.Areas(r.GetString(3)), r.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    /// <summary>
    /// The read permissions of the areas (review H2 and M2, R-762): the codes of the modules' reviewed <see cref="SupportReadable"/> lists that belong to the area's
    /// modules and are, in this customer's catalogue, not sensitive and not retired. A permission on no list is never held (fail closed).
    /// </summary>
    public async Task<IReadOnlySet<string>> PermissionsAsync(IReadOnlyList<string> areas, CancellationToken cancellationToken)
    {
        var allowed = readable.SelectMany(r => r.Readable).ToHashSet(StringComparer.Ordinal);
        var modules = areas.SelectMany(a => a == SupportGrantCodes.Configuration ? ConfigurationModules : [a]).Distinct(StringComparer.Ordinal).ToArray();
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var codes = await Notifications.NotificationConsumer.ReadAsync(c, null, """
            select code from iam.permissions where module_id = any($1) and not is_sensitive and retired_at is null and code like '%.read'
            """, r => r.GetString(0), cancellationToken, (object)modules).ConfigureAwait(false);
        return codes.Where(allowed.Contains).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>One use: a security event of the customer naming the vendor person, a platform audit row, and the last-use time (at most once a minute).</summary>
    public async Task RecordAsync(SupportGrantCheck grant, string method, string path, int status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var now = clock.UtcNow;
        await using (var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, "support.grant.used", "support:" + grant.PlatformUserId, grant.GrantId.ToString(), Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["vendor"] = grant.VendorName, ["method"] = method, ["path"] = path, ["status"] = status }, ControlPlane.Provisioning.BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
            var first = await IdentityDb.ScalarAsync<bool>(c, tx, """
                with before as (select last_used_at is null as first from iam.support_grant_mirrors where grant_ref = $1 for update)
                update iam.support_grant_mirrors m set last_used_at = $2 from before
                where m.grant_ref = $1 and (m.last_used_at is null or m.last_used_at < $2 - interval '1 minute')
                returning before.first
                """, cancellationToken, grant.GrantId, now).ConfigureAwait(false);
            if (first)
            {
                var recipients = await DeviceWipeReminderJob.HoldersAsync(c, tx, SupportGrantPermissions.Decide, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
                var approver = await IdentityDb.ScalarAsync<Guid?>(c, tx, "select decided_by from iam.support_grant_mirrors where grant_ref = $1", cancellationToken, grant.GrantId).ConfigureAwait(false);
                await IdentityDb.RaiseAsync(c, tx, SupportGrantCodes.EventFirstUsed, grant.GrantId, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now,
                    new { recipients = approver is { } a && !recipients.Contains(a) ? recipients.Append(a).ToArray() : recipients, grant_id = grant.GrantId, vendor = grant.VendorName },
                    cancellationToken, "iam.support_grant").ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var cp = new NpgsqlConnection(controlPlane.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(cp, null, "update cp.support_grants set last_used_at = $2 where id = $1 and (last_used_at is null or last_used_at < $2 - interval '1 minute')", cancellationToken, grant.GrantId, now).ConfigureAwait(false);
        var customer = tenantContext is TenantContext { IsResolved: true } bound ? bound.Tenant.TenantId : (Guid?)null;
        await ControlPlane.Platform.PlatformAudit.WriteAsync(cp, null, clock, grant.PlatformUserId, "platform.support.use", customer,
            new { grant = grant.GrantId, code = tenantContext.TenantCode, method, path, status },
            status < 400 ? ControlPlane.Platform.PlatformAudit.Success : ControlPlane.Platform.PlatformAudit.Refused, null, null, cancellationToken).ConfigureAwait(false);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> RefusedMinutes = new();

    /// <summary>
    /// Review M4 (R-762): a token naming a grant the control plane no longer allows is recorded as a security event of the customer (<c>support.grant.refused</c>,
    /// with method and path) and a platform audit row of the vendor person, at most once a minute per grant and host.
    /// </summary>
    public async Task RecordRefusedAsync(Guid grantId, string method, string path, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var minute = now.ToUnixTimeSeconds() / 60;
        if (RefusedMinutes.TryGetValue(grantId, out var last) && last == minute)
        {
            return;
        }

        RefusedMinutes[grantId] = minute;
        if (RefusedMinutes.Count > 1024)
        {
            // Re-review N5: entries older than this minute no longer limit anything.
            foreach (var stale in RefusedMinutes.Where(e => e.Value < minute).Select(e => e.Key).ToList())
            {
                RefusedMinutes.TryRemove(stale, out _);
            }
        }

        if (tenantContext is not TenantContext { IsResolved: true } bound)
        {
            return;
        }

        Guid? vendor = null;
        await using (var cp = new NpgsqlConnection(controlPlane.ConnectionString))
        {
            await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
            vendor = await IdentityDb.ScalarAsync<Guid?>(cp, null, "select platform_user_id from cp.support_grants where id = $1 and tenant_database_id = $2",
                cancellationToken, grantId, bound.Tenant.TenantDatabaseId).ConfigureAwait(false);
            await ControlPlane.Platform.PlatformAudit.WriteAsync(cp, null, clock, vendor, "platform.support.use", bound.Tenant.TenantId,
                new { grant = grantId, code = tenantContext.TenantCode, method, path, status = 401 }, ControlPlane.Platform.PlatformAudit.Refused, null, null, cancellationToken).ConfigureAwait(false);
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, "support.grant.refused", vendor is { } v ? "support:" + v : "support:unknown", grantId.ToString(), Severities.Warning,
            new System.Text.Json.Nodes.JsonObject { ["method"] = method, ["path"] = path }, ControlPlane.Provisioning.BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The job <see cref="SupportGrantCodes.ReminderJob"/> (slice S1.63b, Build item 10; ruling R-765), every ten minutes in the customer's database: an approved grant
/// past its end is marked <c>expired</c> in the customer's copy (the control plane already refuses it on the injected clock), and the people who decide support
/// access are told once when a grant has <see cref="ReminderMinutes"/> or less left.
/// </summary>
public sealed class SupportGrantReminderJob : IJobHandler
{
    /// <summary>How long before its end a grant's "ending soon" notice goes (R-765: a fixed lead, not a customer setting).</summary>
    public const int ReminderMinutes = 30;

    public string Code => SupportGrantCodes.ReminderJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = job.Services.GetRequiredService<IClock>().UtcNow;
        await using var c = await IdentityDb.OpenAsync(job.Services.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var expired = await IdentityDb.ExecuteAsync(c, tx, """
            update iam.support_grant_mirrors set status = 'expired', updated_at = $1, updated_by = $2, row_version = row_version + 1
            where status = 'approved' and expires_at <= $1
            """, cancellationToken, now, ControlPlane.Provisioning.BaselineSeed.SystemUserId).ConfigureAwait(false);
        var due = await ApiClientService.ReadAsync(c, tx, """
            update iam.support_grant_mirrors set reminded_at = $1
            where status = 'approved' and reminded_at is null and expires_at > $1 and expires_at <= $2
            returning grant_ref, platform_user_name, expires_at
            """, r => (Grant: r.GetGuid(0), Vendor: r.GetString(1), Until: r.GetFieldValue<DateTimeOffset>(2)), cancellationToken, now, now.AddMinutes(ReminderMinutes)).ConfigureAwait(false);
        if (due.Count > 0)
        {
            var recipients = await DeviceWipeReminderJob.HoldersAsync(c, tx, SupportGrantPermissions.Decide, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            foreach (var (grant, vendor, until) in due)
            {
                await IdentityDb.RaiseAsync(c, tx, SupportGrantCodes.EventExpiring, grant, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now,
                    new { recipients, grant_id = grant, vendor, until = until.ToString("u", System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken, "iam.support_grant").ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{expired} support grant(s) expired, {due.Count} ending soon.", cancellationToken).ConfigureAwait(false);
    }
}
