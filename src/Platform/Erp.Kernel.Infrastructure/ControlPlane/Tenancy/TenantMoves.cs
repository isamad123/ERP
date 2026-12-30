using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>One move of a customer's database (cp.tenant_moves).</summary>
public sealed record TenantMove(Guid Id, string FromCluster, string ToCluster, string FromRegion, string ToRegion, string FromDatabase, string ToDatabase, string Status,
    string? FailureCode, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? Verification);

/// <summary>What a move did: switched, or failed with the reason and nothing switched.</summary>
public sealed record TenantMoveOutcome(Guid MoveId, bool Switched, string? FailureCode, int TablesCompared, IReadOnlyList<string> Differences);

/// <summary>Another process is moving this customer at this moment: it can neither be moved again nor be ended (R-3720).</summary>
public sealed class TenantMoveRunsException(string code) : InvalidOperationException($"A move of {code} is running in another process; it ends by itself, moved or as before. Only a move whose process is gone can be ended.");

/// <summary>
/// Moving a customer's database to another cluster or region (S1.74a-r1, FR-KRN-TEN-06, ruling R-1252). <see cref="AskAsync"/> records the request
/// <c>tenant_move</c> for a second platform admin; once approved, <see cref="MoveAsync"/>: maintenance on; the customer's logins may no longer connect to the
/// source and open sessions are closed (so nothing is written after the backup's snapshot); encrypted backup; the customer's logins made on the target server
/// from the secret store, as provisioning does; restore there into the customer's own database name; the copy compared table by table with the backup's
/// manifest; then one control-plane transaction switches the database row (cluster and name) and, when the target's region differs, the customer's region,
/// and maintenance is lifted. A failed verification switches nothing: the copy on the target is dropped, the source's connections are given back and it serves
/// again. The source database is never dropped by the product: the move record names it for the operator. The target must be <c>active</c> and not full.
/// </summary>
/// <remarks>
/// Review S1.74a2 M3 (R-1388): a move stopped in this process (cancelled) is cleaned up like a failed one; a copy restored on the target is dropped whenever the
/// move does not switch; an error after the switch is reported from what the control plane holds, never guessed; an approved request runs within 7 days of its
/// approval; and <see cref="AbortAsync"/> (<c>tenant move-abort</c>) recovers a move whose process was killed. <paramref name="beforeVerify"/> is for tests only.
/// <paramref name="requests"/> is the login that owns the requests, where <paramref name="options"/> is the console's login for customers, which has no right to them (G19, R-3372); null: one login does both (the operator's command).
/// </remarks>
public sealed class TenantMoves(ControlPlaneOptions options, ISecretStore secrets, IClock clock, Func<string, CancellationToken, Task>? beforeVerify = null, ControlPlaneOptions? requests = null)
{
    private ControlPlaneOptions Requests => requests ?? options;

    public const string Running = "running";
    public const string Switched = "switched";
    public const string Failed = "failed";

    /// <summary>Asks for a move of <paramref name="code"/> to <paramref name="toCluster"/> (approved by another platform admin through the console requests).</summary>
    public async Task<Guid> AskAsync(PlatformActor actor, string code, string toCluster, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            throw new ArgumentException("A reason (at most 500 characters) is required.", nameof(reason));
        }

        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        // G19: an advisory lock as the console's other requests take it, because the console asks with a login that may only read customers (G31, A34).
        if (await Sql.ScalarAsync<Guid?>(cp, tx, "select id from cp.tenants where code = $1", ct, code).ConfigureAwait(false) is { } known)
        {
            await PlatformRequestStore.LockCustomerAsync(cp, tx, known, ct).ConfigureAwait(false);
        }

        var (tenantId, fromCluster) = await SourceAsync(cp, tx, code, ct, locked: false).ConfigureAwait(false);
        var target = await TargetAsync(cp, tx, toCluster, fromCluster, ct).ConfigureAwait(false);
        if (await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.platform_requests where tenant_id = $1 and kind = $2 and ((status = 'approved' and decided_at > $4) or (status = 'pending' and expires_at > $3)))",
                ct, tenantId, PlatformRequestKinds.TenantMove, clock.UtcNow, clock.UtcNow - PlatformRequestRules.Lifetime).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"A move of {code} is already asked for or approved.");
        }

        var id = await PlatformRequestStore.InsertAsync(cp, tx, clock.UtcNow, actor.Id, PlatformRequestKinds.TenantMove, tenantId, null, reason.Trim(), new { tenant = code, to_cluster = target.Name }, ct).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.move_request", tenantId, new { code, to_cluster = target.Name, request = id }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Carries out the approved move. <paramref name="backupFolder"/> and <paramref name="backupKey"/> are the deployment's backup settings.</summary>
    public async Task<TenantMoveOutcome> MoveAsync(PlatformActor actor, string code, string toCluster, string backupFolder, byte[] backupKey, string? postgresBin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        // Held until this move has ended: nobody else moves the customer, and nobody ends this move while it runs (R-3720).
        await using var claim = await CustomerClaim.TryAsync(options, CustomerClaim.Move, code, ct).ConfigureAwait(false) ?? throw new TenantMoveRunsException(code);
        var now = clock.UtcNow;
        Guid moveId, requestId, databaseId, tenantId;
        ClusterInfo source, target;
        string fromRegion, toRegion, fromDatabase;
        await using (var cp = await OpenAsync(ct).ConfigureAwait(false))
        await using (var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            Guid fromClusterId;
            (tenantId, fromClusterId) = await SourceAsync(cp, tx, code, ct).ConfigureAwait(false);
            target = await TargetAsync(cp, tx, toCluster, fromClusterId, ct).ConfigureAwait(false);
            await using var asked = await PlatformConsole.PlatformDb.OpenAsync(Requests, ct).ConfigureAwait(false);
            requestId = await Sql.ScalarAsync<Guid?>(asked, null, """
                select id from cp.platform_requests where tenant_id = $1 and kind = $2 and status = 'approved' and payload ->> 'to_cluster' = $3 and decided_at > $4
                order by decided_at desc limit 1
                """, ct, tenantId, PlatformRequestKinds.TenantMove, target.Name, now - PlatformRequestRules.Lifetime).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No approved request moves {code} to {target.Name} (an approval is good for 7 days); ask with tenant move-request and have another platform admin approve it.");
            var sourceName = await Sql.ScalarAsync<string>(cp, tx, "select name from cp.db_clusters where id = $1", ct, fromClusterId).ConfigureAwait(false);
            source = await TenantProvisioner.ReadClusterAsync(cp, tx, sourceName!, ct).ConfigureAwait(false);
            (databaseId, fromDatabase) = (await Sql.ScalarAsync<Guid>(cp, tx, "select id from cp.tenant_databases where tenant_id = $1 and env_type = 'production' and status = 'ready'", ct, tenantId).ConfigureAwait(false),
                TenantLogins.DatabaseName(code));
            if (databaseId == Guid.Empty)
            {
                throw new InvalidOperationException($"The database of {code} is not ready (in maintenance, migrating or retired); a move starts from a ready database.");
            }

            fromDatabase = await Sql.ScalarAsync<string>(cp, tx, "select database_name from cp.tenant_databases where id = $1", ct, databaseId).ConfigureAwait(false) ?? fromDatabase;
            fromRegion = (await Sql.ScalarAsync<string>(cp, tx, "select region_code from cp.db_clusters where id = $1", ct, source.Id).ConfigureAwait(false))!;
            toRegion = (await Sql.ScalarAsync<string>(cp, tx, "select region_code from cp.db_clusters where id = $1", ct, target.Id).ConfigureAwait(false))!;
            moveId = Guid.CreateVersion7(now);
            await Sql.ExecuteAsync(cp, tx, """
                insert into cp.tenant_moves (id, tenant_id, tenant_database_id, platform_request_id, from_cluster_id, to_cluster_id, from_region_code, to_region_code,
                    from_database, to_database, started_by, started_at, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, 'running', $12, $11, $12, $11)
                """, ct, moveId, tenantId, databaseId, requestId, source.Id, target.Id, fromRegion, toRegion, fromDatabase, NoCopy, actor.Id, now).ConfigureAwait(false);
            await Sql.ExecuteAsync(cp, tx, """
                update cp.tenant_databases set status = 'maintenance', maintenance_reason = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1
                """, ct, databaseId, "tenant move to " + target.Name, now, actor.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.move_start", tenantId, new { code, from = source.Name, to = target.Name, move = moveId, request = requestId }, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var admin = new ClusterAdministrator(secrets);
        var appSecretRef = "tenant/" + code;
        var toDatabase = TenantLogins.DatabaseName(code);
        var file = Path.Combine(backupFolder, $"{code}-move-{now:yyyyMMddHHmmss}-{moveId.ToString("N")[..6]}.erpbak");
        var switching = false;
        try
        {
            await claim.CheckAsync(ct).ConfigureAwait(false);
            // Nothing written after the snapshot: the customer's logins (all but the backup login) lose connect on the source and their sessions end.
            await SourceConnectAsync(admin, source, fromDatabase, code, allow: false, ct).ConfigureAwait(false);
            Directory.CreateDirectory(backupFolder);
            await new TenantBackup(options, secrets, clock, postgresBin).BackupAsync(actor, code, file, backupKey, ct).ConfigureAwait(false);

            await using (var connection = await admin.OpenServerAsync(target, ct).ConfigureAwait(false))
            {
                await using (var from = await admin.OpenServerAsync(source, ct).ConfigureAwait(false))
                {
                    // One server registered under two names: the customer's logins are there already, and the console's login of the target's name may work with them only once it has them.
                    if (await ClusterAdministrator.ServerAsync(from, ct).ConfigureAwait(false) == await ClusterAdministrator.ServerAsync(connection, ct).ConfigureAwait(false))
                    {
                        await ClusterConsoleLogin.GiveNewAsync(from, target.Name, [.. TenantLogins.All.Select(l => TenantLogins.LoginName(code, l.Kind))], ct).ConfigureAwait(false);
                    }
                }

                await admin.EnsureLoginsAsync(connection, target.Name, appSecretRef, kind => TenantLogins.LoginName(code, kind), ct).ConfigureAwait(false);
                // The customer's own name on the target; a cluster on the same database server (registered apart for capacity) already holds that name.
                if (await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_database where datname = $1)", ct, toDatabase).ConfigureAwait(false))
                {
                    toDatabase = $"{TenantLogins.DatabaseName(code)}_mv{now:yyMMddHHmm}";
                }
            }

            // The copy says which move made it, and only then does the move name it: whatever drops a copy later asks for this word.
            var verification = await new TenantBackup(options, secrets, clock, postgresBin).RestoreForMoveAsync(actor, code, appSecretRef, file, target, toDatabase, backupKey, ct, async (connection, token) =>
            {
                await Sql.ExecuteAsync(connection, null, $"comment on database {Sql.Identifier(toDatabase)} is '{CopyWord(moveId)}'", token).ConfigureAwait(false);
                await RecordTargetNameAsync(moveId, toDatabase, token).ConfigureAwait(false);
            }, beforeVerify).ConfigureAwait(false);
            if (!verification.Verified)
            {
                return await FailAsync(actor, code, moveId, databaseId, requestId, source, target, fromDatabase, toDatabase, "verification", verification).ConfigureAwait(false);
            }

            await using (var connection = await admin.OpenServerAsync(target, ct).ConfigureAwait(false))
            {
                await ClusterAdministrator.GrantDatabaseAsync(connection, toDatabase, code, ct).ConfigureAwait(false);
            }

            await claim.CheckAsync(ct).ConfigureAwait(false);
            switching = true;
            await SwitchAsync(actor, code, moveId, tenantId, databaseId, requestId, source, target, fromDatabase, toDatabase, fromRegion, toRegion, verification, ct).ConfigureAwait(false);
            return new TenantMoveOutcome(moveId, true, null, verification.TablesCompared, []);
        }
        catch (Exception e)
        {
            // An error at the switch's commit may come after the server committed it: the control plane says what happened.
            if (switching && await SwitchedAsync(databaseId, target.Id, toDatabase).ConfigureAwait(false))
            {
                await MarkSwitchedAsync(moveId, requestId, actor).ConfigureAwait(false);
                if (e is OperationCanceledException)
                {
                    throw;
                }

                return new TenantMoveOutcome(moveId, true, null, 0, []);
            }

            var failure = e is OperationCanceledException ? "interrupted" : e is MoveEndedException ? EndedElsewhere : Migration.MigrationFailure.Describe(e).Item1;
            var outcome = await FailAsync(actor, code, moveId, databaseId, requestId, source, target, fromDatabase, toDatabase, failure, null).ConfigureAwait(false);
            if (e is OperationCanceledException)
            {
                throw;
            }

            return outcome;
        }
    }

    /// <summary>The result of <see cref="AbortAsync"/>: the move ended, whether its switch had in fact happened, whether a target copy was dropped, and where one is left because its server could not be reached.</summary>
    public sealed record AbortOutcome(Guid MoveId, bool WasSwitched, bool TargetDropped, string? CopyLeft = null);

    /// <summary>
    /// <c>tenant move-abort</c> (review S1.74a2 M3, R-1388): ends a move left <c>running</c> by a process that was killed. When the control plane already points at the
    /// target, the move is recorded as switched (nothing else is touched). Otherwise the customer's logins get connect on the source again, maintenance is lifted,
    /// the copy this move made on the target is dropped, and the move ends <c>failed</c> (<c>interrupted</c>); the approved request stays usable (within its 7 days).
    /// </summary>
    public async Task<AbortOutcome> AbortAsync(PlatformActor actor, string code, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A reason is required.", nameof(reason));
        }

        await using var claim = await CustomerClaim.TryAsync(options, CustomerClaim.Move, code, ct).ConfigureAwait(false) ?? throw new TenantMoveRunsException(code);
        Guid moveId, databaseId, requestId, toClusterId, fromClusterId;
        string fromDatabase, toDatabase;
        await using (var cp = await OpenAsync(ct).ConfigureAwait(false))
        {
            var row = (await PlatformConsole.PlatformDb.ReadAsync(cp, null, """
                select m.id, m.tenant_database_id, m.platform_request_id, m.to_cluster_id, m.from_cluster_id, m.from_database, m.to_database
                from cp.tenant_moves m join cp.tenants t on t.id = m.tenant_id where t.code = $1 and m.status = 'running' order by m.started_at desc limit 1
                """, r => (r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3), r.GetGuid(4), r.GetString(5), r.GetString(6)), ct, code).ConfigureAwait(false))
                .Cast<(Guid, Guid, Guid, Guid, Guid, string, string)?>().FirstOrDefault()
                ?? throw new InvalidOperationException($"{code} has no move running.");
            (moveId, databaseId, requestId, toClusterId, fromClusterId, fromDatabase, toDatabase) = row;
        }

        if (await SwitchedAsync(databaseId, toClusterId, toDatabase).ConfigureAwait(false))
        {
            await MarkSwitchedAsync(moveId, requestId, actor).ConfigureAwait(false);
            return new AbortOutcome(moveId, true, false);
        }

        ClusterInfo source, target;
        await using (var cp = await OpenAsync(ct).ConfigureAwait(false))
        {
            source = await TenantProvisioner.ReadClusterAsync(cp, null, (await Sql.ScalarAsync<string>(cp, null, "select name from cp.db_clusters where id = $1", ct, fromClusterId).ConfigureAwait(false))!, ct).ConfigureAwait(false);
            target = await TenantProvisioner.ReadClusterAsync(cp, null, (await Sql.ScalarAsync<string>(cp, null, "select name from cp.db_clusters where id = $1", ct, toClusterId).ConfigureAwait(false))!, ct).ConfigureAwait(false);
        }

        var admin = new ClusterAdministrator(secrets);
        var copy = await EndAsync(admin, code, moveId, databaseId, source, target, fromDatabase, toDatabase, "interrupted", null, actor,
                (cp, tx, copy) => PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.move_aborted", null, new { code, move = moveId, reason = reason.Trim(), copy }, CancellationToken.None)).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{code} has no move running.");
        return new AbortOutcome(moveId, false, copy == CopyDropped, copy == CopyLeft ? $"{target.Name}: {toDatabase}" : null);
    }

    /// <summary>What a move that has made no copy yet names as its target.</summary>
    private const string NoCopy = "";

    /// <summary>The failure code of a move that found itself ended by somebody else: it changed nothing and dropped its own copy.</summary>
    public const string EndedElsewhere = "ended";

    private static string CopyWord(Guid moveId) => "erp tenant move " + moveId.ToString("D");

    /// <summary>The move is no longer the one the control plane knows as running, or the customer's database is no longer the one it copied: nothing may be switched.</summary>
    private sealed class MoveEndedException() : Exception("The move was ended elsewhere.");

    private async Task<bool> SwitchedAsync(Guid databaseId, Guid targetClusterId, string toDatabase)
    {
        await using var cp = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        return await Sql.ScalarAsync<bool>(cp, null, "select exists (select 1 from cp.tenant_databases where id = $1 and db_cluster_id = $2 and database_name = $3)", CancellationToken.None,
            databaseId, targetClusterId, toDatabase).ConfigureAwait(false);
    }

    /// <summary>The switch committed but its caller did not learn it: the move and the request say so now (idempotent).</summary>
    private async Task MarkSwitchedAsync(Guid moveId, Guid requestId, PlatformActor actor)
    {
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_moves set status = $2, finished_at = coalesce(finished_at, $3), updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1 and status = 'running'
            """, CancellationToken.None, moveId, Switched, now, actor.Id).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await PlatformConsole.PlatformRequestStore.EndApprovedAsync(Requests, requestId, PlatformRequestStatuses.Applied, actor.Id, now, new { move = moveId, switched = true }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The moves of a customer, newest first (console read and <c>tenant move</c> output).</summary>
    public async Task<IReadOnlyList<TenantMove>> ListAsync(string code, CancellationToken ct)
    {
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Sql.Command(cp, null, """
            select m.id, f.name, t.name, m.from_region_code, m.to_region_code, m.from_database, m.to_database, m.status, m.failure_code, m.started_at, m.finished_at, m.verification::text
            from cp.tenant_moves m join cp.tenants c on c.id = m.tenant_id join cp.db_clusters f on f.id = m.from_cluster_id join cp.db_clusters t on t.id = m.to_cluster_id
            where c.code = $1 order by m.started_at desc
            """, [code]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TenantMove>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new TenantMove(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetFieldValue<DateTimeOffset>(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10), reader.IsDBNull(11) ? null : reader.GetString(11)));
        }

        return rows;
    }

    /// <summary><c>cluster status</c>: an operator marks a server full, draining or retired (provisioning and moves take only an active one) or active again.</summary>
    public async Task SetClusterStatusAsync(PlatformActor actor, string cluster, string status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (status is not ("active" or "full" or "draining" or "retired"))
        {
            throw new ArgumentException("The status is active, full, draining or retired.", nameof(status));
        }

        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        var changed = await Sql.ExecuteAsync(cp, tx, "update cp.db_clusters set status = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where name = $1",
            ct, cluster, status, clock.UtcNow, actor.Id).ConfigureAwait(false);
        if (changed == 0)
        {
            throw new InvalidOperationException($"Cluster {cluster} is not registered.");
        }

        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "cluster.status", null, new { cluster, status }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task RecordTargetNameAsync(Guid moveId, string toDatabase, CancellationToken ct)
    {
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        if (await Sql.ExecuteAsync(cp, null, "update cp.tenant_moves set to_database = $2 where id = $1 and status = 'running'", ct, moveId, toDatabase).ConfigureAwait(false) != 1)
        {
            throw new MoveEndedException();
        }
    }

    private async Task SwitchAsync(PlatformActor actor, string code, Guid moveId, Guid tenantId, Guid databaseId, Guid requestId, ClusterInfo source, ClusterInfo target, string fromDatabase, string toDatabase,
        string fromRegion, string toRegion, RestoreVerification verification, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Only while this move is the running one and the customer's database is the one it copied, closed since then (R-3720).
        if (!await StillRunsAsync(cp, tx, moveId, ct).ConfigureAwait(false) || await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_databases set db_cluster_id = $2, database_name = $3, status = 'ready', maintenance_reason = null, updated_at = $4, updated_by = $5, row_version = row_version + 1
            where id = $1 and status = 'maintenance' and db_cluster_id = $6 and database_name = $7
            """, ct, databaseId, target.Id, toDatabase, now, actor.Id, source.Id, fromDatabase).ConfigureAwait(false) != 1)
        {
            throw new MoveEndedException();
        }

        if (!string.Equals(fromRegion, toRegion, StringComparison.Ordinal))
        {
            await Sql.ExecuteAsync(cp, tx, "update cp.tenants set region_code = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                ct, tenantId, toRegion, now, actor.Id).ConfigureAwait(false);
        }

        await FinishAsync(cp, tx, moveId, Switched, null, Summary(verification), now, actor.Id, ct).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.move_switch", tenantId,
            new { code, from = source.Name, to = target.Name, from_region = fromRegion, to_region = toRegion, tables = verification.TablesCompared, move = moveId, source_database_kept = true }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        // After the switch: if this fails, the caller finds the customer on the target and says it once more (MarkSwitchedAsync).
        await PlatformConsole.PlatformRequestStore.EndApprovedAsync(Requests, requestId, PlatformRequestStatuses.Applied, actor.Id, now, new { move = moveId, switched = true }, ct).ConfigureAwait(false);
    }

    private async Task<TenantMoveOutcome> FailAsync(PlatformActor actor, string code, Guid moveId, Guid databaseId, Guid requestId, ClusterInfo source, ClusterInfo target, string fromDatabase, string toDatabase, string failure,
        RestoreVerification? verification)
    {
        // Never with the caller's token: whatever happened, the source must serve again.
        var ct = CancellationToken.None;
        var admin = new ClusterAdministrator(secrets);
        if (await EndAsync(admin, code, moveId, databaseId, source, target, fromDatabase, toDatabase, failure, verification, actor,
                (cp, tx, copy) => PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.move_failed", null, new { code, move = moveId, failure, copy }, ct)).ConfigureAwait(false) is null)
        {
            // Somebody ended it: the source, its maintenance and the request are theirs. The copy is this move's own, and goes unless it is what the customer is served from.
            if (!await SwitchedAsync(databaseId, target.Id, toDatabase).ConfigureAwait(false))
            {
                await DropCopyAsync(admin, target, toDatabase, moveId).ConfigureAwait(false);
            }

            return new TenantMoveOutcome(moveId, false, EndedElsewhere, 0, []);
        }

        var now = clock.UtcNow;
        if (failure != "interrupted")
        {
            // An interrupted move keeps its approved request (it may run again within the 7 days); any other failure ends it.
            await PlatformConsole.PlatformRequestStore.EndApprovedAsync(Requests, requestId, PlatformRequestStatuses.Failed, actor.Id, now, new { move = moveId, error = failure }, ct).ConfigureAwait(false);
        }

        return new TenantMoveOutcome(moveId, false, failure, verification?.TablesCompared ?? 0, verification?.Differences ?? []);
    }

    /// <summary>Whether the control plane still knows this move as running; holds its row until the transaction ends, so that a switch and an end never both happen.</summary>
    private static async Task<bool> StillRunsAsync(NpgsqlConnection cp, NpgsqlTransaction tx, Guid moveId, CancellationToken ct) =>
        await Sql.ScalarAsync<Guid?>(cp, tx, "select id from cp.tenant_moves where id = $1 and status = 'running' for update", ct, moveId).ConfigureAwait(false) is not null;

    private const string CopyNone = "none", CopyDropped = "dropped", CopyLeft = "left";

    /// <summary>
    /// Ends a running move that switched nothing: its copy goes, the source serves again and the row says why. Everything happens while the move's row is held, so a switch that is on its way comes first or not at all.
    /// Answers what became of the copy (a target server that is gone must not keep the customer closed: the copy is then left and named), or null, and nothing touched, when the move is not running any more.
    /// </summary>
    private async Task<string?> EndAsync(ClusterAdministrator admin, string code, Guid moveId, Guid databaseId, ClusterInfo source, ClusterInfo target, string fromDatabase, string toDatabase, string failure,
        RestoreVerification? verification, PlatformActor actor, Func<NpgsqlConnection, NpgsqlTransaction, string, Task> audit)
    {
        var ct = CancellationToken.None;
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await StillRunsAsync(cp, tx, moveId, ct).ConfigureAwait(false))
        {
            return null;
        }

        string copy;
        try
        {
            copy = await DropCopyAsync(admin, target, toDatabase, moveId).ConfigureAwait(false) ? CopyDropped : CopyNone;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            copy = CopyLeft;
        }

        await SourceConnectAsync(admin, source, fromDatabase, code, allow: true, ct).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_databases set status = 'ready', maintenance_reason = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'maintenance'
            """, ct, databaseId, now, actor.Id).ConfigureAwait(false);
        await FinishAsync(cp, tx, moveId, Failed, failure.Length > 40 ? failure[..40] : failure, verification is null ? null : Summary(verification), now, actor.Id, ct).ConfigureAwait(false);
        await audit(cp, tx, copy).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return copy;
    }

    private static async Task FinishAsync(NpgsqlConnection cp, NpgsqlTransaction tx, Guid moveId, string status, string? failure, JsonObject? verification, DateTimeOffset now, Guid actor, CancellationToken ct) =>
        await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_moves set status = $2, failure_code = $3, verification = $4, finished_at = $5, updated_at = $5, updated_by = $6, row_version = row_version + 1 where id = $1
            """, ct, moveId, status, failure, verification is null ? null : new Identity.JsonPayload(verification.ToJsonString()), now, actor).ConfigureAwait(false);

    /// <summary>Table names and counts only, never values.</summary>
    private static JsonObject Summary(RestoreVerification v) => new()
    {
        ["tables_compared"] = v.TablesCompared,
        ["mismatches"] = v.Differences.Count,
        ["mismatched_tables"] = new JsonArray([.. v.Differences.Take(50).Select(d => (JsonNode)d)]),
    };

    /// <summary>Takes the customer's logins' connect right on the source away (and ends their sessions), or gives it back.</summary>
    private static async Task SourceConnectAsync(ClusterAdministrator admin, ClusterInfo source, string database, string code, bool allow, CancellationToken ct)
    {
        await using var connection = await admin.OpenServerAsync(source, ct).ConfigureAwait(false);
        foreach (var (kind, _) in TenantLogins.All.Where(l => l.Kind != TenantLogins.Backup))
        {
            var login = Sql.Identifier(TenantLogins.LoginName(code, kind));
            await Sql.ExecuteAsync(connection, null, allow
                ? $"grant connect on database {Sql.Identifier(database)} to {login}"
                : $"revoke connect on database {Sql.Identifier(database)} from {login}", ct).ConfigureAwait(false);
        }

        if (!allow)
        {
            await Sql.ExecuteAsync(connection, null, """
                select pg_terminate_backend(pid) from pg_stat_activity where datname = $1 and usename <> $2 and pid <> pg_backend_pid()
                """, ct, database, TenantLogins.LoginName(code, TenantLogins.Backup)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drops the copy this move made: the database of that name that carries the move's own word (<see cref="CopyWord"/>).
    /// </summary>
    private static async Task<bool> DropCopyAsync(ClusterAdministrator admin, ClusterInfo target, string database, Guid moveId)
    {
        if (database == NoCopy)
        {
            return false;
        }

        await using var connection = await admin.OpenServerAsync(target, CancellationToken.None).ConfigureAwait(false);
        if (!await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_database where datname = $1 and shobj_description(oid, 'pg_database') = $2)", CancellationToken.None, database, CopyWord(moveId)).ConfigureAwait(false))
        {
            return false;
        }

        await Sql.ExecuteAsync(connection, null, $"drop database if exists {Sql.Identifier(database)} with (force)", CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private static async Task<(Guid TenantId, Guid ClusterId)> SourceAsync(NpgsqlConnection cp, NpgsqlTransaction tx, string code, CancellationToken ct, bool locked = true)
    {
        await using var command = Sql.Command(cp, tx, $"""
            select t.id, d.db_cluster_id from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
            where t.code = $1 and t.status in ('active', 'suspended') {(locked ? "for update of t" : string.Empty)}
            """, [code]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? (reader.GetGuid(0), reader.GetGuid(1))
            : throw new InvalidOperationException($"Customer {code} is not registered or not active.");
    }

    private static async Task<ClusterInfo> TargetAsync(NpgsqlConnection cp, NpgsqlTransaction tx, string toCluster, Guid fromClusterId, CancellationToken ct)
    {
        var target = await TenantProvisioner.ReadClusterAsync(cp, tx, toCluster, ct).ConfigureAwait(false);
        if (target.Id == fromClusterId)
        {
            throw new InvalidOperationException($"The customer is already on cluster {toCluster}.");
        }

        var databases = await Sql.ScalarAsync<long>(cp, tx, "select count(*) from cp.tenant_databases where db_cluster_id = $1 and status <> 'retired'", ct, target.Id).ConfigureAwait(false);
        return target.Status != "active" || databases >= target.MaxDatabases
            ? throw new InvalidOperationException($"Cluster {target.Name} does not accept databases (status {target.Status}, {databases} of {target.MaxDatabases}).")
            : target;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(ct).ConfigureAwait(false);
        return cp;
    }
}
