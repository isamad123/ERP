using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// The console side of moving a customer to another database server (slice G19, R-3379; FR-KRN-TEN-06). The move is the one of the operator's command (<see cref="TenantMoves"/>), unchanged: asked for here with the
/// sign-in login, approved on the requests page by a platform admin, then carried out in this host's background with the customers' login.
/// </summary>
public sealed class PlatformMoves(PlatformConsoleOptions console, ControlPlaneOptions apiOptions, ISecretStore secrets, IClock clock, PlatformOperationRegistry registry, Action<string> forget, CancellationToken stopping) : IPlatformMoves
{
    private const string Kind = "move";

    private static PlatformActor Actor(PlatformCaller caller) => new(caller.UserId, caller.Email, caller.Role);

    private static string Key(string code) => code.Trim().ToLowerInvariant();

    private TenantMoves Mover => new(console.Customers, secrets, clock, requests: apiOptions);

    public async Task<PlatformRequestResult> AskAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        var error = string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > 500 ? PlatformErrors.ReasonRequired : string.IsNullOrWhiteSpace(body.ToCluster) ? PlatformErrors.InvalidRequest : null;
        if (error is null)
        {
            try
            {
                var id = await new TenantMoves(apiOptions, secrets, clock).AskAsync(Actor(caller), Key(code), body.ToCluster!.Trim(), body.Reason!, cancellationToken).ConfigureAwait(false);
                await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
                return new PlatformRequestResult(true, Request: await PlatformRequestStore.GetAsync(c, null, id, clock.UtcNow, false, cancellationToken).ConfigureAwait(false));
            }
            catch (InvalidOperationException)
            {
                error = PlatformErrors.TenantState; // not registered or active, already asked for, or the server takes no database: the page shows which servers do
            }
        }

        await RefusedAsync(caller, "platform.request.ask." + PlatformRequestKinds.TenantMove, code, error, request, cancellationToken).ConfigureAwait(false);
        return PlatformRequestResult.Refused(error);
    }

    public async Task<PlatformOperationResult> StartAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        var key = Key(code);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var approved = await ApprovedAsync(c, key, cancellationToken).ConfigureAwait(false);
        var error = approved is null ? PlatformRequestErrors.NotApproved : console.BackupFolder is not { Length: > 0 } || console.BackupKey is not { Length: > 0 } ? PlatformErrors.BackupNotConfigured : null;
        // A move by the operator's command, or on another host, is as much a move as one of this host (R-3720).
        if (error is null && await CustomerClaim.HeldAsync(c, CustomerClaim.Move, key, cancellationToken).ConfigureAwait(false))
        {
            error = PlatformErrors.BackupBusy;
        }

        if (error is null && !registry.TryStart(Kind, key, ["move"], clock.UtcNow, out _))
        {
            error = PlatformErrors.BackupBusy;
        }

        if (error is not null)
        {
            await RefusedAsync(caller, "platform.move.start", code, error, request, cancellationToken).ConfigureAwait(false);
            return PlatformOperationResult.Refused(error);
        }

        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.move.start", null, new { code = key, to_cluster = approved }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var run = registry.Find(Kind, key)!;
        _ = Task.Run(() => RunAsync(Actor(caller), key, approved!, run), CancellationToken.None);
        return new PlatformOperationResult(true, State: run.State());
    }

    private async Task RunAsync(PlatformActor actor, string code, string cluster, PlatformOperationRegistry.Run run)
    {
        try
        {
            var outcome = await Mover.MoveAsync(actor, code, cluster, console.BackupFolder!, BackupCipher.KeyFromSetting(console.BackupKey), console.PostgresBin, stopping).ConfigureAwait(false);
            if (outcome.Switched)
            {
                run.StepDone("move");
                run.Succeed(clock.UtcNow);
            }
            else
            {
                run.Fail(clock.UtcNow, outcome.FailureCode ?? "failed", [.. outcome.Differences.Take(20)]); // names of tables, never a value
            }
        }
        catch (Exception e)
        {
            run.Fail(clock.UtcNow, e is OperationCanceledException ? "interrupted" : Migration.MigrationFailure.Describe(e).Item1);
        }
        finally
        {
            forget(code);
        }
    }

    public async Task<PlatformMoveView?> StateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var key = Key(code);
        var run = registry.Find(Kind, key)?.State(); // before the rows: a move that ends in between is read again, never shown as ended with the rows of before
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        if (await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", cancellationToken, key).ConfigureAwait(false) is null)
        {
            return null;
        }

        var cluster = await PlatformDb.ScalarAsync<string>(c, null, """
            select s.name from cp.tenant_databases d join cp.db_clusters s on s.id = d.db_cluster_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'
            """, cancellationToken, key).ConfigureAwait(false);
        return new PlatformMoveView(cluster, await ApprovedAsync(c, key, cancellationToken).ConfigureAwait(false), await CutOffAsync(c, key, cancellationToken).ConfigureAwait(false), run);
    }

    /// <summary>A move is cut off when it is written down as running and no process holds it; asked before and after, because a move may begin or end between the two questions.</summary>
    private static async Task<bool> CutOffAsync(Npgsql.NpgsqlConnection c, string key, CancellationToken ct) =>
        !await CustomerClaim.HeldAsync(c, CustomerClaim.Move, key, ct).ConfigureAwait(false) && await RunningAsync(c, key, ct).ConfigureAwait(false) && !await CustomerClaim.HeldAsync(c, CustomerClaim.Move, key, ct).ConfigureAwait(false);

    private static Task<bool> RunningAsync(Npgsql.NpgsqlConnection c, string key, CancellationToken ct) => PlatformDb.ScalarAsync<bool>(c, null, "select exists (select 1 from cp.tenant_moves m join cp.tenants t on t.id = m.tenant_id where t.code = $1 and m.status = 'running')", ct, key);

    /// <summary>The server an approval that is still good names.</summary>
    private Task<string?> ApprovedAsync(Npgsql.NpgsqlConnection c, string key, CancellationToken ct) => PlatformDb.ScalarAsync<string>(c, null, """
        select r.payload ->> 'to_cluster' from cp.platform_requests r join cp.tenants t on t.id = r.tenant_id
        where t.code = $1 and r.kind = 'tenant_move' and r.status = 'approved' and r.decided_at > $2 order by r.decided_at desc limit 1
        """, ct, key, clock.UtcNow - PlatformRequestRules.Lifetime);

    public async Task<PlatformOperationResult> AbortAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        var key = Key(code);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        // A move is ended only when nobody runs it: one that runs, here or anywhere, ends by itself, moved or as before.
        var error = string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > 500 ? PlatformErrors.ReasonRequired : !await CutOffAsync(c, key, cancellationToken).ConfigureAwait(false) ? PlatformErrors.TenantState : null;
        if (error is null)
        {
            try
            {
                await Mover.AbortAsync(Actor(caller), key, body.Reason!.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                error = PlatformErrors.TenantState; // it was taken up or ended meanwhile
            }
        }

        if (error is not null)
        {
            await RefusedAsync(caller, "platform.move.abort", code, error, request, cancellationToken).ConfigureAwait(false);
            return PlatformOperationResult.Refused(error);
        }

        forget(key);
        return new PlatformOperationResult(true);
    }

    private async Task RefusedAsync(PlatformCaller caller, string action, string code, string error, PlatformRequestInfo request, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(apiOptions, ct).ConfigureAwait(false);
        var tenantId = await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", ct, Key(code)).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, action, tenantId, new { code = Key(code), error }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, ct).ConfigureAwait(false);
    }
}
