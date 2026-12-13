using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

/// <summary>A notice for the platform's on-call address (slice S1.63a, R-678). Codes only: never a customer value or a secret.</summary>
public sealed record FleetAlert(string Kind, int RunNo, string? TenantCode, string? Code)
{
    public const string TenantMaintenance = "tenant_maintenance";
    public const string TenantFailed = "tenant_failed";
    public const string RunStopped = "run_stopped";
    public const string RollbackFailed = "rollback_failed";

    /// <summary>The notice in plain English (platform staff texts are English only, R-358).</summary>
    public (string Subject, string Text) Words() => Kind switch
    {
        TenantMaintenance => ($"Fleet run {RunNo}: {TenantCode} is in maintenance", $"Fleet run {RunNo} could not migrate {TenantCode} ({Code}). The customer's database is in maintenance and answers no requests; every other customer goes on. Open the fleet dashboard to retry, hold or roll back."),
        TenantFailed => ($"Fleet run {RunNo}: {TenantCode} was not migrated", $"Fleet run {RunNo} did not migrate {TenantCode} ({Code}). Nothing was changed in the customer's database and it keeps working. Open the fleet dashboard to retry."),
        RunStopped => ($"Fleet run {RunNo} stopped", $"Fleet run {RunNo} stopped ({Code}). Tenants not yet migrated wait. Open the fleet dashboard: retry the failed tenants, then resume, or abort the run."),
        RollbackFailed => ($"Fleet run {RunNo}: rollback of {TenantCode} failed", $"The rollback of {TenantCode} (fleet run {RunNo}) failed ({Code}). The customer's database is unchanged and still in maintenance."),
        _ => ($"Fleet run {RunNo}", $"Fleet run {RunNo}: {Kind} {TenantCode} {Code}"),
    };
}

/// <summary>Where fleet notices go: the operator relay in the API host, the terminal in the migrator.</summary>
public interface IFleetAlerts
{
    Task NotifyAsync(FleetAlert alert, CancellationToken cancellationToken);
}

/// <summary>The API host's notices: e-mail to <c>Platform:OnCallEmail</c> through the operator relay; nothing without the setting (R-678).</summary>
public sealed class MailFleetAlerts(IPlatformMailer mailer, string? onCallEmail) : IFleetAlerts
{
    public async Task NotifyAsync(FleetAlert alert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alert);
        if (onCallEmail is { Length: > 0 } to)
        {
            var (subject, text) = alert.Words();
            await mailer.SendOnCallAsync(to, subject, text, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>The migrator's notices: printed for the operator who runs the command.</summary>
public sealed class WriterFleetAlerts(TextWriter output) : IFleetAlerts
{
    public async Task NotifyAsync(FleetAlert alert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alert);
        await output.WriteLineAsync("NOTICE: " + alert.Words().Text).ConfigureAwait(false);
    }
}

/// <summary>
/// What the fleet services need (slice S1.63a). <c>Requests</c> is the login that writes platform requests and reads the dashboard (the API host's
/// sign-in login); <c>Customers</c> is the login that changes customer databases' rows and fleet runs (the console login, R-099). The migrator gives
/// its owner login for both. Backups need the folder, the key and the PostgreSQL tools.
/// </summary>
public sealed record FleetOptions(
    ControlPlaneOptions Requests, ControlPlaneOptions Customers, ISecretStore Secrets, IClock Clock, MigrationSet Migrations,
    string? BackupFolder, string? BackupKey, string? PostgresBin, IFleetAlerts Alerts)
{
    public bool BackupConfigured => BackupFolder is { Length: > 0 } && BackupKey is { Length: > 0 };
}

/// <summary>
/// How work is carried out: the console starts it in the host's background (like provisioning, S1.17b) and answers at once; the migrator waits for it
/// (R-670). The work gets the token that ends it: the host's stopping token, or the command's own.
/// </summary>
public delegate Task FleetLauncher(Func<CancellationToken, Task> work);

/// <summary>
/// Holds a run for one process: a session advisory lock on the control plane, on a connection of its own (no pooling, so a crash or a closed connection
/// frees it). An executor and a retry take it, so two processes never work on the same run (R-670).
/// </summary>
public sealed class FleetClaim : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly long _key;

    private FleetClaim(NpgsqlConnection connection, long key, Guid runId)
    {
        _connection = connection;
        _key = key;
        RunId = runId;
    }

    public Guid RunId { get; }

    public static async Task<FleetClaim?> TryAsync(ControlPlaneOptions options, Guid runId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false, ApplicationName = "erp-fleet" };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var key = await Platform.Sql.ScalarAsync<long>(connection, null, "select hashtextextended('erp.fleet:' || $1::text, 0)", cancellationToken, runId).ConfigureAwait(false);
            if (await Platform.Sql.ScalarAsync<bool>(connection, null, "select pg_try_advisory_lock($1)", cancellationToken, key).ConfigureAwait(false))
            {
                return new FleetClaim(connection, key, runId);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Keeps the claim while the work runs (review M4): every <paramref name="interval"/> the run's heartbeat is written through the claim's own
    /// connection (a no-op unless the run is running). When that fails the connection is gone and its lock with it, so <paramref name="lost"/> is
    /// cancelled and the work stops at its next step; a second process may now take the run.
    /// </summary>
    public async Task KeepAsync(Func<DateTimeOffset> now, TimeSpan interval, CancellationTokenSource lost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(lost);
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await Platform.Sql.ExecuteAsync(_connection, null, "update cp.fleet_runs set heartbeat_at = $2 where id = $1 and status = 'running'", cancellationToken, RunId, now()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                await lost.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>Test seam (review M4): closes the claim's connection as a lost network or a server limit would.</summary>
    internal Task BreakAsync() => _connection.CloseAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Platform.Sql.ExecuteAsync(_connection, null, "select pg_advisory_unlock($1)", CancellationToken.None, _key).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            // The connection is gone (or was closed); the lock went with it.
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
