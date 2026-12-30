using Erp.BuildingBlocks.Domain.Time;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>One row of the customer list (FR-ADM-PLT-01, the columns the control plane holds in Release 1.0).</summary>
public sealed record TenantSummary(
    string Code, string Name, string Status, string RegionCode, string Cluster, string DatabaseStatus, string? SchemaVersion,
    string? Edition, string? EntitlementStatus, IReadOnlyList<string> Modules, bool LegalHold, DateTimeOffset? LastBackupAt, DateTimeOffset? LastRestoreTestAt);

/// <summary>
/// Customer lifecycle actions available in Release 1.0 (FR-KRN-TEN-09, FR-ADM-PLT-11): suspend and resume. Neither
/// deletes or changes customer data; a suspended customer is served as a locked licence (sign-in, licence page and allowed exports only; slice S1.09 ruling Q5) until resumed. Closing and
/// deleting a customer who leaves is <see cref="Offboarding.OffboardingService"/> (slice G19), a move <see cref="Tenancy.TenantMoves"/>. Every action is recorded in cp.platform_audit.
/// </summary>
public sealed class TenantLifecycle(ControlPlaneOptions options, IClock clock, ControlPlaneOptions? requests = null)
{
    public Task SuspendAsync(PlatformActor actor, string code, string reason, CancellationToken cancellationToken) =>
        ChangeStatusAsync(actor, code, "active", "suspended", "tenant.suspend", reason, cancellationToken);

    public Task ResumeAsync(PlatformActor actor, string code, string reason, CancellationToken cancellationToken) =>
        ChangeStatusAsync(actor, code, "suspended", "active", "tenant.resume", reason, cancellationToken);

    private async Task ChangeStatusAsync(PlatformActor actor, string code, string from, string to, string action, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, transaction, """
            update cp.tenants set status = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1
            where code = $1 and status = $2 returning id, legal_hold
            """, [code, from, to, clock.UtcNow, actor.Id]);
        Guid id;
        bool legalHold;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Customer {code} is not {from}.");
            }

            id = reader.GetGuid(0);
            legalHold = reader.GetBoolean(1);
        }

        await PlatformAudit.WriteAsync(connection, transaction, clock, actor, action, id, new { code, from, to, reason, legal_hold = legalHold }, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Legal hold on or off (FR-ADM-PLT-11; slice S1.17b, ruling Q8). It changes no customer data; the reason is in the platform audit. Returns false when it already was so.</summary>
    public async Task<bool> SetLegalHoldAsync(PlatformActor actor, string code, bool hold, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, "select 1 from cp.tenant_offboardings where tenant_id = (select id from cp.tenants where code = $1) and status in ('closed', 'deleting') for update", cancellationToken, code).ConfigureAwait(false);
        var id = await Sql.ScalarAsync<Guid?>(connection, transaction, "select id from cp.tenants where code = $1 and legal_hold <> $2 for update", cancellationToken, code, hold).ConfigureAwait(false);
        if (id is null)
        {
            return false;
        }

        await Sql.ExecuteAsync(connection, transaction, "update cp.tenants set legal_hold = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", cancellationToken, id, hold, clock.UtcNow, actor.Id).ConfigureAwait(false);
        if (hold)
        {
            // G19 (R-3375): a deletion that waits or was approved is asked for and approved anew once the hold is lifted; one that began stops before its next step.
            await Offboarding.OffboardingStore.VoidDeletionApartAsync(requests ?? options, id.Value, "legal_hold", actor.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }

        await PlatformAudit.WriteAsync(connection, transaction, clock, actor, hold ? "tenant.legal_hold_on" : "tenant.legal_hold_off", id, new { code, reason }, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Records a completed backup or a verified restore drill (FR-ADM-DAT-08).</summary>
    public async Task RecordBackupAsync(PlatformActor actor, string code, bool restoreTest, object details, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var column = restoreTest ? "last_restore_test_at" : "last_backup_at";
        var tenantId = await Sql.ScalarAsync<Guid>(connection, transaction, $"""
            update cp.tenant_databases d set {column} = $2, updated_at = $2, updated_by = $3, row_version = d.row_version + 1
            from cp.tenants t where t.id = d.tenant_id and t.code = $1 and d.env_type = 'production' returning t.id
            """, cancellationToken, code, now, actor.Id).ConfigureAwait(false);
        if (tenantId == Guid.Empty)
        {
            throw new InvalidOperationException($"Customer {code} is not registered.");
        }

        await PlatformAudit.WriteAsync(connection, transaction, clock, actor, restoreTest ? "tenant.restore_test" : "tenant.backup", tenantId, details, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TenantSummary>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, """
            select t.code, t.name, t.status, t.region_code, c.name, d.status, d.schema_version, e.edition, e.status,
                   coalesce((select array_agg(m.module_id order by m.module_id) from cp.tenant_module_versions m where m.tenant_database_id = d.id), '{}'),
                   t.legal_hold, d.last_backup_at, d.last_restore_test_at
            from cp.tenants t
            join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
            join cp.db_clusters c on c.id = d.db_cluster_id
            left join lateral (
                -- One row per customer (S1.03 review finding 9): the entitlement in force, as EntitlementSelection.InForce picks it
                -- (the highest version among the current row and the scheduled rows whose start date has come).
                select x.edition, x.status from cp.entitlements x
                where x.tenant_id = t.id and x.status <> 'superseded' and (x.status <> 'scheduled' or x.effective_from <= $1)
                order by x.version desc limit 1) e on true
            order by t.code
            """, [DateOnly.FromDateTime(clock.UtcNow.UtcDateTime)]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<TenantSummary>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new TenantSummary(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetFieldValue<string[]>(9), reader.GetBoolean(10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11), reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12)));
        }

        return rows;
    }
}
