using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

/// <summary>
/// Fleet releases (FR-KRN-TEN-11, FR-ADM-PLT-05; slice S1.63a Build items 1 to 4; rulings R-670 to R-676): plan a run in batches with canaries first,
/// start it (a run over production databases waits for a second platform person), pause, resume, abort; retry, hold and roll back a tenant a run left in
/// maintenance; put a database into maintenance or take it out by hand (a second person for production). The console and the migrator share it; the
/// <see cref="FleetLauncher"/> decides whether the work runs in the background (console) or while the caller waits (migrator). Every action is in the
/// platform audit. Reads are in <see cref="FleetReads"/>.
/// </summary>
public sealed partial class FleetService(FleetOptions o, FleetLauncher launch)
{
    /// <summary>A run that has not ended (one at a time; R-672).</summary>
    private const string OpenStatuses = "('planned', 'approval', 'running', 'paused')";

    private const long PlanLock = 0x45_52_50_46_4C_54; // "ERPFLT": serializes planning (run numbers, one open run)

    private readonly FleetReads _reads = new(o);

    public FleetReads Reads => _reads;

    // ------------------------------------------------------------------ plan

    public async Task<FleetResult> PlanAsync(PlatformActor actor, FleetPlanBody body, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(body);
        var canaries = Codes(body.CanaryCodes);
        var named = Codes(body.TenantCodes);
        var request = new FleetPlanRequest(canaries, body.FlaggedCanaries ?? true, body.BatchSize ?? 10, body.FailureLimitPercent, body.MaxParallel);
        var backupFirst = body.BackupFirst ?? true;
        var error = FleetRules.Validate(request) ?? (backupFirst && !o.BackupConfigured ? PlatformErrors.BackupNotConfigured : null);
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        if (error is not null)
        {
            await AuditAsync(c, null, actor, "platform.fleet.plan", null, new { error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock($1)", ct, PlanLock).ConfigureAwait(false);
        if (await PlatformDb.ScalarAsync<bool>(c, tx, $"select exists (select 1 from cp.fleet_runs where status in {OpenStatuses})", ct).ConfigureAwait(false))
        {
            error = FleetErrors.OpenRun;
        }
        else if (canaries.Count > 0 && await PlatformDb.ScalarAsync<long>(c, tx, "select count(*) from cp.tenants where code = any($1)", ct, (object)canaries.ToArray()).ConfigureAwait(false) != canaries.Count)
        {
            error = FleetErrors.UnknownCanary;
        }

        var release = FleetReads.ReleaseModules(o.Migrations);
        if (error is null && release.Count == 0)
        {
            error = FleetErrors.NothingToMigrate; // no migrations folder on this host
        }

        var (modules, files, digests) = FleetReads.Parameters(release);
        var candidates = error is not null ? [] : await PlatformDb.ReadAsync(c, tx, $"""
            select d.id, t.code, d.env_type, cl.name, coalesce(d.is_canary, false), d.status
            from cp.tenant_databases d
            join cp.tenants t on t.id = d.tenant_id
            join cp.db_clusters cl on cl.id = d.db_cluster_id
            where t.status in ('active', 'suspended', 'offboarding') and d.status in ('ready', 'migrating', 'maintenance')
              and (cardinality($1::text[]) = 0 or t.code = any($1))
              and {FleetReads.PendingPredicate("$2", "$3", "$4")}
              and (d.status <> 'maintenance' or t.code = any($1))
            """, r => (Candidate: new FleetCandidate(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4)), Status: r.GetString(5)),
            ct, named.ToArray(), modules, files, digests).ConfigureAwait(false);
        if (error is null && candidates.Count == 0)
        {
            error = FleetErrors.NothingToMigrate;
        }

        if (error is not null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            await AuditAsync(c, null, actor, "platform.fleet.plan", null, new { error, tenants = named, canaries }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        var batches = FleetRules.Plan(candidates.Select(x => x.Candidate), request);
        var now = o.Clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var runNo = await PlatformDb.ScalarAsync<int>(c, tx, "select coalesce(max(run_no), 0) + 1 from cp.fleet_runs", ct).ConfigureAwait(false);
        var plan = new JsonObject
        {
            ["batchSize"] = request.BatchSize,
            ["batches"] = new JsonArray([.. batches.Select(b => (JsonNode)new JsonObject { ["no"] = b.No, ["canary"] = b.Canary, ["databases"] = new JsonArray([.. b.Databases.Select(d => (JsonNode)JsonValue.Create(d.ToString()))]) })]),
        };
        var rule = new JsonObject { ["codes"] = new JsonArray([.. canaries.Select(x => (JsonNode)JsonValue.Create(x))]), ["flagged"] = request.FlaggedCanaries, ["nonProductionFirst"] = true };
        var production = candidates.Any(x => FleetRules.IsProduction(x.Candidate.EnvType));
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.fleet_runs (id, run_no, target_version, plan, canary_rule, failure_limit_percent, max_parallel, backup_first, continue_on_canary_failure,
                                       includes_production, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4::jsonb, $5::jsonb, $6, $7, $8, $9, $10, 'planned', $11, $12, $11, $12)
            """, ct, id, runNo, FleetReads.ReleaseVersion(release), plan.ToJsonString(), rule.ToJsonString(), request.FailureLimitPercent!.Value, request.MaxParallel!.Value,
            backupFirst, body.ContinueOnCanaryFailure ?? false, production, now, actor.Id).ConfigureAwait(false);
        // Review L6: every tenant row of the plan in one statement.
        var placed = batches.SelectMany(b => b.Databases.Select(d => (Batch: b, Database: d))).ToList();
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.fleet_run_tenants (id, fleet_run_id, tenant_database_id, batch_no, is_canary, attempts, status, created_at, created_by, updated_at, updated_by)
            select x.id, $2, x.database_id, x.batch_no, x.is_canary, 0, 'pending', $3, $4, $3, $4
            from unnest($1::uuid[], $5::uuid[], $6::int[], $7::bool[]) as x(id, database_id, batch_no, is_canary)
            """, ct, placed.Select(_ => Guid.CreateVersion7(now)).ToArray(), id, now, actor.Id, placed.Select(p => p.Database).ToArray(),
            placed.Select(p => p.Batch.No).ToArray(), placed.Select(p => p.Batch.Canary).ToArray()).ConfigureAwait(false);

        await AuditAsync(c, tx, actor, "platform.fleet.plan", null, new
        {
            run = runNo, tenants = candidates.Count, batches = batches.Count, canaries = batches.Where(b => b.Canary).Sum(b => b.Databases.Count),
            failure_limit_percent = request.FailureLimitPercent, max_parallel = request.MaxParallel, backup_first = backupFirst, production,
        }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new FleetResult(true, Run: await _reads.RunAsync(id, ct).ConfigureAwait(false));
    }

    // ------------------------------------------------------------------ start, pause, resume, abort

    public async Task<FleetResult> StartAsync(PlatformActor actor, Guid runId, string? reason, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var run = await _reads.RunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
        {
            return FleetResult.Missing;
        }

        var waiting = run.Status == FleetRunStatuses.Approval && run.RequestStatus is PlatformRequestStatuses.Pending or PlatformRequestStatuses.Approved;
        var error = run.Status is not (FleetRunStatuses.Planned or FleetRunStatuses.Approval) || waiting ? FleetErrors.RunState
            : run.IncludesProduction && (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) ? PlatformErrors.ReasonRequired
            : run.BackupFirst && !o.BackupConfigured ? PlatformErrors.BackupNotConfigured
            : null;
        if (error is not null)
        {
            await AuditRunAsync(actor, "platform.fleet.start", run, new { run = run.RunNo, error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        if (run.IncludesProduction)
        {
            // R-671: a second platform person approves; the run starts when the approval is given (PlatformRequests → ApplyApprovedAsync).
            Guid requestId;
            var now = o.Clock.UtcNow;
            await using (var r = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false))
            await using (var rtx = await r.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                requestId = await PlatformRequestStore.InsertAsync(r, rtx, now, actor.Id, PlatformRequestKinds.FleetRun, null, null, reason!.Trim(), new { run = runId, run_no = run.RunNo }, ct).ConfigureAwait(false);
                await rtx.CommitAsync(ct).ConfigureAwait(false);
            }

            await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
            var moved = await PlatformDb.ExecuteAsync(c, null, """
                update cp.fleet_runs set status = 'approval', request_id = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1
                where id = $1 and status in ('planned', 'approval')
                """, ct, runId, requestId, now, actor.Id).ConfigureAwait(false);
            if (moved == 0)
            {
                await WithdrawRequestAsync(requestId, actor, ct).ConfigureAwait(false);
                return FleetResult.Refused(FleetErrors.RunState);
            }

            await AuditAsync(c, null, actor, "platform.fleet.start", null, new { run = run.RunNo, request = requestId, held = true }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
            return new FleetResult(true, Run: await _reads.RunAsync(runId, ct).ConfigureAwait(false), RequestId: requestId);
        }

        return await BeginAsync(actor, runId, run.RunNo, startedBy: actor.Id, fromStatuses: ["planned"], "platform.fleet.start", info, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An approved request of a fleet kind, carried out by <see cref="PlatformRequests"/> as the approver (FR-XM-32 by analogy: the asker never decides).
    /// Returns the refusal key, or null, and what happened (no secret).
    /// </summary>
    public async Task<(string? Error, object Result)> ApplyApprovedAsync(PlatformActor applier, PlatformRequestRow request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(request);
        var info = PlatformRequestInfo.CommandLine with { UserAgent = "request " + request.Id };
        switch (request.Kind)
        {
            case PlatformRequestKinds.FleetRun:
                {
                    var runId = request.Payload.GetProperty("run").GetGuid();
                    var run = await _reads.RunAsync(runId, ct).ConfigureAwait(false);
                    if (run is null || run.Status != FleetRunStatuses.Approval || run.RequestId != request.Id)
                    {
                        return (FleetErrors.RunState, new { });
                    }

                    var done = await BeginAsync(applier, runId, run.RunNo, request.RequestedBy, ["approval"], "platform.fleet.start", info, ct).ConfigureAwait(false);
                    return (done.Done ? null : done.Error, new { run = run.RunNo });
                }

            case PlatformRequestKinds.TenantMaintenance:
                {
                    var database = request.Payload.GetProperty("database").GetGuid();
                    var on = request.Payload.GetProperty("on").GetBoolean();
                    var error = await SetMaintenanceAsync(applier, database, on, $"{request.Reason} (request {request.Id})", info, ct).ConfigureAwait(false);
                    return (error, new { tenant = request.TenantCode, on });
                }

            case PlatformRequestKinds.FleetRollback:
                {
                    var rowId = request.Payload.GetProperty("row").GetGuid();
                    var error = await StartRollbackAsync(applier, rowId, ct).ConfigureAwait(false);
                    return (error, new { tenant = request.TenantCode, started = error is null });
                }

            default:
                return (PlatformErrors.InvalidRequest, new { });
        }
    }

    public async Task<FleetResult> PauseAsync(PlatformActor actor, Guid runId, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var moved = await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_runs set status = 'paused', stop_reason = 'paused', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'running'
            """, ct, runId, o.Clock.UtcNow, actor.Id).ConfigureAwait(false);
        return await AfterAsync(c, actor, runId, moved > 0, "platform.fleet.pause", info, ct).ConfigureAwait(false);
    }

    public async Task<FleetResult> ResumeAsync(PlatformActor actor, Guid runId, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var run = await _reads.RunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
        {
            return FleetResult.Missing;
        }

        // Review M4: a running run is taken over only when its executor stopped writing its heartbeat (interrupted); otherwise it is busy.
        string? error = run.Status is not (FleetRunStatuses.Paused or FleetRunStatuses.Running) ? FleetErrors.RunState
            : run.Status == FleetRunStatuses.Running && !run.Interrupted ? FleetErrors.Busy
            : null;
        if (error is null && FleetRules.StopReason(await _reads.StatesAsync(runId, ct).ConfigureAwait(false), run.ContinueOnCanaryFailure, run.FailureLimitPercent) is { } stop)
        {
            error = FleetRules.ResumeRefusal(stop); // R-672: retry the failed tenant first, or abort
        }

        if (error is null && run.BackupFirst && !o.BackupConfigured)
        {
            error = PlatformErrors.BackupNotConfigured;
        }

        if (error is not null)
        {
            await AuditRunAsync(actor, "platform.fleet.resume", run, new { run = run.RunNo, error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        return await BeginAsync(actor, runId, run.RunNo, startedBy: null, fromStatuses: ["paused", "running"], "platform.fleet.resume", info, ct).ConfigureAwait(false);
    }

    public async Task<FleetResult> AbortAsync(PlatformActor actor, Guid runId, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = o.Clock.UtcNow;
        Guid? request;
        int moved;
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            request = (await PlatformDb.ReadAsync(c, tx, $"select request_id from cp.fleet_runs where id = $1 and status in {OpenStatuses} for update", r => r.IsDBNull(0) ? (Guid?)null : r.GetGuid(0), ct, runId).ConfigureAwait(false)).FirstOrDefault();
            moved = await PlatformDb.ExecuteAsync(c, tx, $"""
                update cp.fleet_runs set status = 'aborted', stop_reason = 'aborted', finished_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where id = $1 and status in {OpenStatuses}
                """, ct, runId, now, actor.Id).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(c, tx, """
                update cp.fleet_run_tenants set status = 'skipped', updated_at = $2, updated_by = $3, row_version = row_version + 1 where fleet_run_id = $1 and status = 'pending'
                """, ct, runId, now, actor.Id).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        if (moved > 0 && request is { } waiting)
        {
            await WithdrawRequestAsync(waiting, actor, ct).ConfigureAwait(false);
        }

        return await AfterAsync(c, actor, runId, moved > 0, "platform.fleet.abort", info, ct).ConfigureAwait(false);
    }

    /// <summary>Moves the run to running, takes its claim and launches the executor; Busy when another process works on the run.</summary>
    private async Task<FleetResult> BeginAsync(PlatformActor actor, Guid runId, int runNo, Guid? startedBy, string[] fromStatuses, string action, PlatformRequestInfo info, CancellationToken ct)
    {
        var claim = await FleetClaim.TryAsync(o.Customers, runId, ct).ConfigureAwait(false);
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        if (claim is null)
        {
            await AuditAsync(c, null, actor, action, null, new { run = runNo, error = FleetErrors.Busy }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(FleetErrors.Busy);
        }

        var now = o.Clock.UtcNow;
        var moved = await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_runs
            set status = 'running', stop_reason = null, heartbeat_at = $2, started_at = coalesce(started_at, $2), started_by = coalesce(started_by, $4),
                updated_at = $2, updated_by = $3, row_version = row_version + 1
            where id = $1 and status = any($5)
            """, ct, runId, now, actor.Id, startedBy, fromStatuses).ConfigureAwait(false);
        if (moved == 0)
        {
            await claim.DisposeAsync().ConfigureAwait(false);
            await AuditAsync(c, null, actor, action, null, new { run = runNo, error = FleetErrors.RunState }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(FleetErrors.RunState);
        }

        await AuditAsync(c, null, actor, action, null, new { run = runNo }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        await launch(token => ExecuteAsync(claim, actor, token)).ConfigureAwait(false);
        return new FleetResult(true, Run: await _reads.RunAsync(runId, CancellationToken.None).ConfigureAwait(false));
    }

    private async Task<FleetResult> AfterAsync(NpgsqlConnection c, PlatformActor actor, Guid runId, bool moved, string action, PlatformRequestInfo info, CancellationToken ct)
    {
        var run = await _reads.RunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
        {
            return FleetResult.Missing;
        }

        await AuditAsync(c, null, actor, action, null, moved ? new { run = run.RunNo } : new { run = run.RunNo, error = FleetErrors.RunState }, moved ? PlatformAudit.Success : PlatformAudit.Refused, info, ct).ConfigureAwait(false);
        return moved ? new FleetResult(true, Run: run) : FleetResult.Refused(FleetErrors.RunState);
    }

    private async Task WithdrawRequestAsync(Guid requestId, PlatformActor actor, CancellationToken ct)
    {
        await using var r = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(r, null, """
            update cp.platform_requests set status = 'withdrawn', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status in ('pending', 'approved')
            """, ct, requestId, o.Clock.UtcNow, actor.Id).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private static List<string> Codes(IReadOnlyList<string>? codes) =>
        (codes ?? []).Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    internal Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction? tx, PlatformActor actor, string action, Guid? tenantId, object details, string outcome, PlatformRequestInfo info, CancellationToken ct) =>
        PlatformAudit.WriteAsync(c, tx, o.Clock, actor.Id, action, tenantId, details, outcome, info.IpAddress, info.CorrelationId, ct);

    private async Task AuditRunAsync(PlatformActor actor, string action, FleetRunRow run, object details, string outcome, PlatformRequestInfo info, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await AuditAsync(c, null, actor, action, null, details, outcome, info, ct).ConfigureAwait(false);
    }

    internal static string Stamp(DateTimeOffset now) => now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    internal static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value);
}
