using System.Globalization;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Fleet;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Host.Migrator;

/// <summary>
/// The migrator's fleet commands (slice S1.63a Build item 4, R-670): the same <see cref="FleetService"/> as the console, run in the foreground. A run over
/// production databases is started by the console's approval of its request (or continued here with <c>fleet resume</c> after that); retries and resumes
/// work here while the operator waits. Operator output, not end-user UI, so it is not localized.
/// </summary>
internal static class FleetCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, Func<string, string?> optional, ControlPlaneOptions controlPlane,
        ISecretStore secrets, IClock clock, MigrationSet migrations, Func<string, string, CancellationToken, Task<PlatformActor>> authorize, CancellationToken ct)
    {
        var folder = optional("backup-folder") ?? Environment.GetEnvironmentVariable("ERP_BACKUP_FOLDER");
        var options = new FleetOptions(controlPlane, controlPlane, secrets, clock, migrations, folder, Environment.GetEnvironmentVariable("ERP_BACKUP_KEY"),
            Environment.GetEnvironmentVariable("ERP_PG_BIN"), new WriterFleetAlerts(output));
        var fleet = new FleetService(options, work => work(ct));
        var info = PlatformRequestInfo.CommandLine;
        switch (command)
        {
            case "fleet status":
                return await StatusAsync(fleet, output, optional("run"), controlPlane, ct).ConfigureAwait(false);
            case "fleet plan":
                {
                    var actor = await authorize(PlatformPermissions.FleetRun, command, ct).ConfigureAwait(false);
                    var body = new FleetPlanBody(List(optional("canaries")), YesNo(optional("flagged")), Int(optional("batch-size")),
                        optional("limit") is { } limit ? decimal.Parse(limit, NumberStyles.Number, CultureInfo.InvariantCulture) : null, Int(optional("parallel")),
                        YesNo(optional("backup")), YesNo(optional("continue-after-canary")), List(optional("tenants")));
                    var result = Done(await fleet.PlanAsync(actor, body, info, ct).ConfigureAwait(false));
                    var run = result.Run!;
                    await output.WriteLineAsync($"fleet run {run.RunNo} planned: {run.Counts.Total} database(s) in {run.Batches} batch(es) up to {run.TargetVersion}, failure limit {run.FailureLimitPercent.ToString(CultureInfo.InvariantCulture)} %, {run.MaxParallel} at once, backup first {(run.BackupFirst ? "yes" : "no")}{(run.IncludesProduction ? "; production: starting it needs a second platform person" : string.Empty)}").ConfigureAwait(false);
                    return 0;
                }

            case "fleet start" or "fleet resume":
                {
                    var actor = await authorize(PlatformPermissions.FleetRun, command, ct).ConfigureAwait(false);
                    var runId = await RunIdAsync(controlPlane, option("run"), ct).ConfigureAwait(false);
                    var result = Done(command == "fleet start"
                        ? await fleet.StartAsync(actor, runId, optional("reason"), info, ct).ConfigureAwait(false)
                        : await fleet.ResumeAsync(actor, runId, info, ct).ConfigureAwait(false));
                    if (result.RequestId is { } request)
                    {
                        await output.WriteLineAsync($"fleet run {result.Run?.RunNo}: waiting for a second platform person (request {request}); the run starts when it is approved in the console").ConfigureAwait(false);
                        return 0;
                    }

                    return await StatusAsync(fleet, output, option("run"), controlPlane, ct).ConfigureAwait(false);
                }

            case "fleet pause" or "fleet abort":
                {
                    var actor = await authorize(PlatformPermissions.FleetRun, command, ct).ConfigureAwait(false);
                    var runId = await RunIdAsync(controlPlane, option("run"), ct).ConfigureAwait(false);
                    var result = Done(command == "fleet pause" ? await fleet.PauseAsync(actor, runId, info, ct).ConfigureAwait(false) : await fleet.AbortAsync(actor, runId, info, ct).ConfigureAwait(false));
                    await output.WriteLineAsync($"fleet run {result.Run!.RunNo}: {result.Run.Status}").ConfigureAwait(false);
                    return 0;
                }

            case "fleet retry" or "fleet hold":
                {
                    var actor = await authorize(PlatformPermissions.FleetRetry, command, ct).ConfigureAwait(false);
                    var rowId = await RowIdAsync(controlPlane, option("run"), option("tenant"), ct).ConfigureAwait(false);
                    Done(command == "fleet retry" ? await fleet.RetryAsync(actor, rowId, info, ct).ConfigureAwait(false) : await fleet.HoldAsync(actor, rowId, info, ct).ConfigureAwait(false));
                    var row = (await fleet.Reads.TenantAsync(rowId, ct).ConfigureAwait(false))!;
                    await output.WriteLineAsync(Line(row)).ConfigureAwait(false);
                    return row.Status is FleetTenantStatuses.Succeeded || command == "fleet hold" ? 0 : 3;
                }

            case "fleet maintenance":
                {
                    var actor = await authorize(PlatformPermissions.FleetRun, command, ct).ConfigureAwait(false);
                    var on = YesNo(option("on")) ?? throw new ArgumentException("--on is yes or no.");
                    var result = Done(await fleet.AskMaintenanceAsync(actor, option("tenant"), on, optional("reason"), info, ct).ConfigureAwait(false));
                    await output.WriteLineAsync($"{option("tenant")}: maintenance {(on ? "on" : "off")} asked (request {result.RequestId}); a second platform person decides it in the console").ConfigureAwait(false);
                    return 0;
                }

            case "fleet rollback":
                {
                    var actor = await authorize(PlatformPermissions.FleetRun, command, ct).ConfigureAwait(false);
                    var rowId = await RowIdAsync(controlPlane, option("run"), option("tenant"), ct).ConfigureAwait(false);
                    var result = Done(await fleet.AskRollbackAsync(actor, rowId, optional("reason"), info, ct).ConfigureAwait(false));
                    await output.WriteLineAsync($"{option("tenant")}: rollback asked (request {result.RequestId}); a second platform person decides it in the console, which restores the backup").ConfigureAwait(false);
                    return 0;
                }

            default:
                throw new ArgumentException($"Unknown command '{command}'.");
        }
    }

    private static async Task<int> StatusAsync(FleetService fleet, TextWriter output, string? runNo, ControlPlaneOptions controlPlane, CancellationToken ct)
    {
        if (runNo is null)
        {
            await output.WriteLineAsync("run\tstatus\tstop\ttarget\ttenants\tsucceeded\tmaintenance\tfailed\tskipped\tpending\tcreated").ConfigureAwait(false);
            foreach (var r in (await fleet.Reads.RunsAsync(null, FleetReads.MaxPage, ct).ConfigureAwait(false)).Rows)
            {
                await output.WriteLineAsync(string.Join('\t', r.RunNo.ToString(CultureInfo.InvariantCulture), r.Interrupted ? "interrupted" : r.Status, r.StopReason ?? "-", r.TargetVersion,
                    r.Counts.Total, r.Counts.Succeeded, r.Counts.Maintenance, r.Counts.Failed, r.Counts.Skipped, r.Counts.Pending, r.CreatedAt.ToString("u", CultureInfo.InvariantCulture))).ConfigureAwait(false);
            }

            return 0;
        }

        var runId = await RunIdAsync(controlPlane, runNo, ct).ConfigureAwait(false);
        var run = (await fleet.Reads.RunAsync(runId, ct).ConfigureAwait(false))!;
        await output.WriteLineAsync($"fleet run {run.RunNo}: {(run.Interrupted ? "interrupted" : run.Status)}{(run.StopReason is { } stop ? $" ({stop})" : string.Empty)}; {run.Counts.Succeeded} succeeded, {run.Counts.Maintenance} in maintenance, {run.Counts.Failed} failed, {run.Counts.Skipped} skipped, {run.Counts.Pending} pending").ConfigureAwait(false);
        string? after = null;
        do
        {
            var page = (await fleet.Reads.RunTenantsAsync(runId, null, after, FleetReads.MaxPage, ct).ConfigureAwait(false))!;
            foreach (var row in page.Rows)
            {
                await output.WriteLineAsync("  " + Line(row)).ConfigureAwait(false);
            }

            after = page.Next;
        }
        while (after is not null);
        return run.Status == FleetRunStatuses.Completed && run.Counts.Maintenance == 0 && run.Counts.Failed == 0 ? 0 : 3;
    }

    private static string Line(FleetTenantRow r) =>
        $"batch {r.BatchNo}{(r.IsCanary ? " (canary)" : string.Empty)} {r.TenantCode} [{r.EnvType}]: {r.Status}{(r.Resolution is { } res ? $", {res}" : string.Empty)}"
        + $"{(r.ErrorCode is { } e ? $" {e}: {r.ErrorText}" : string.Empty)}{(r.ToVersion is { } v ? $" -> {v}" : string.Empty)}, attempts {r.Attempts}";

    private static FleetResult Done(FleetResult result) =>
        result.Done ? result : throw new InvalidOperationException(result.NotFound ? "not found" : $"refused: {result.Error}");

    private static async Task<Guid> RunIdAsync(ControlPlaneOptions controlPlane, string runNo, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(controlPlane.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select id from cp.fleet_runs where run_no = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = int.Parse(runNo, NumberStyles.None, CultureInfo.InvariantCulture) });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid? ?? throw new InvalidOperationException($"Fleet run {runNo} does not exist.");
    }

    private static async Task<Guid> RowIdAsync(ControlPlaneOptions controlPlane, string runNo, string tenantCode, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(controlPlane.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select x.id from cp.fleet_run_tenants x join cp.fleet_runs r on r.id = x.fleet_run_id join cp.tenant_databases d on d.id = x.tenant_database_id join cp.tenants t on t.id = d.tenant_id
            where r.run_no = $1 and t.code = $2 and d.env_type = 'production'
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = int.Parse(runNo, NumberStyles.None, CultureInfo.InvariantCulture) });
        command.Parameters.Add(new NpgsqlParameter { Value = tenantCode.Trim().ToLowerInvariant() });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid? ?? throw new InvalidOperationException($"Customer {tenantCode} is not in fleet run {runNo}.");
    }

    private static List<string>? List(string? value) => value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool? YesNo(string? value) => value switch
    {
        null => null,
        "yes" => true,
        "no" => false,
        _ => throw new ArgumentException($"'{value}' is not yes or no."),
    };

    private static int? Int(string? value) => value is null ? null : int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
}
