namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>
/// What an operator asks to plan (slice S1.63a; R-671, R-672): customers named as canaries, whether flagged databases are canaries too, the batch size,
/// the failure limit (percent, required), the parallelism (required), backup first (default on), continue after a failed canary (default off), and
/// optionally only these customers. A database in maintenance is taken only when its customer is named in <c>TenantCodes</c>.
/// </summary>
public sealed record FleetPlanBody(
    IReadOnlyList<string>? CanaryCodes, bool? FlaggedCanaries, int? BatchSize, decimal? FailureLimitPercent, int? MaxParallel, bool? BackupFirst, bool? ContinueOnCanaryFailure,
    IReadOnlyList<string>? TenantCodes);

/// <summary>Counts of a run's tenants by status.</summary>
public sealed record FleetCounts(int Total, int Pending, int Running, int Succeeded, int Failed, int Maintenance, int Skipped);

/// <summary>A fleet run as the dashboard shows it. <c>Interrupted</c>: running without a heartbeat for 5 minutes (R-670).</summary>
public sealed record FleetRunRow(
    Guid Id, int RunNo, string Status, string? StopReason, string TargetVersion, decimal FailureLimitPercent, int MaxParallel, bool BackupFirst, bool ContinueOnCanaryFailure,
    bool IncludesProduction, int Batches, FleetCounts Counts, Guid? RequestId, string? RequestStatus, string? CreatedByEmail, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, DateTimeOffset? HeartbeatAt, bool Interrupted);

/// <summary>One tenant of a run: what happened, the failure's code and text (never a customer value), the backup taken, the operator's decision.</summary>
public sealed record FleetTenantRow(
    Guid Id, Guid RunId, int RunNo, string TenantCode, string EnvType, int BatchNo, bool IsCanary, string Status, int Attempts, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? FromVersion, string? ToVersion, string? ErrorCode, string? ErrorText, bool HasBackup, string? Resolution, DateTimeOffset? ResolvedAt, string? ReplacedDatabase, string DatabaseStatus)
{
    /// <summary>Review M3: when the row's backup snapshot was taken; a rollback loses what was written between it and <see cref="MaintenanceSince"/>.</summary>
    public DateTimeOffset? BackupTakenAt { get; init; }

    /// <summary>When the customer's database went into maintenance (writes stop there).</summary>
    public DateTimeOffset? MaintenanceSince { get; init; }
}

/// <summary>One customer database on the dashboard: module versions installed, modules with newer migrations in this release, maintenance state.</summary>
public sealed record FleetDatabaseRow(
    string TenantCode, string TenantName, string EnvType, string TenantStatus, string DatabaseStatus, bool Canary, string? SchemaVersion, string? MaintenanceReason,
    DateTimeOffset? MaintenanceSince, IReadOnlyDictionary<string, string> Modules, IReadOnlyList<string> Pending);

/// <summary>The release the console runs (its shipped migration versions per module) and the fleet in numbers.</summary>
public sealed record FleetOverview(
    string ReleaseVersion, IReadOnlyDictionary<string, string> ReleaseModules, int Databases, int WithPending, int InMaintenance, FleetRunRow? OpenRun);

public sealed record FleetDatabasePage(IReadOnlyList<FleetDatabaseRow> Rows, string? Next);

public sealed record FleetRunPage(IReadOnlyList<FleetRunRow> Rows, string? Next);

public sealed record FleetTenantPage(IReadOnlyList<FleetTenantRow> Rows, string? Next);

/// <summary>The outcome of a fleet action: done (with the run or tenant, or the request that holds it for a second person), refused with a key, or not found.</summary>
public sealed record FleetResult(bool Done, string? Error = null, bool NotFound = false, FleetRunRow? Run = null, FleetTenantRow? Tenant = null, Guid? RequestId = null)
{
    public static FleetResult Refused(string error) => new(false, error);

    public static readonly FleetResult Missing = new(false, NotFound: true);
}

/// <summary>
/// The fleet dashboard and fleet releases of the platform console (FR-KRN-TEN-11, FR-ADM-PLT-05; slice S1.63a). Runs migrate customer databases in
/// batches with canaries first; a failed tenant goes into maintenance without stopping the others; retry, hold and roll back per tenant. Starting a run
/// over production databases, maintenance by hand and a rollback wait for a second platform person. Nothing here reads a customer's business data.
/// </summary>
public interface IPlatformFleet
{
    Task<FleetOverview> OverviewAsync(PlatformCaller caller, CancellationToken cancellationToken);

    /// <summary>Customer databases by code from <paramref name="after"/>; <paramref name="filter"/> is <c>pending</c>, <c>maintenance</c> or empty.</summary>
    Task<FleetDatabasePage> DatabasesAsync(PlatformCaller caller, string? search, string? filter, string? after, int limit, CancellationToken cancellationToken);

    /// <summary>Runs, newest first, from the cursor <paramref name="before"/> (a value of <c>Next</c>).</summary>
    Task<FleetRunPage> RunsAsync(PlatformCaller caller, string? before, int limit, CancellationToken cancellationToken);

    Task<FleetRunRow?> RunAsync(PlatformCaller caller, Guid runId, CancellationToken cancellationToken);

    /// <summary>A run's tenants in batch order from the cursor <paramref name="after"/>; <paramref name="status"/> filters.</summary>
    Task<FleetTenantPage?> RunTenantsAsync(PlatformCaller caller, Guid runId, string? status, string? after, int limit, CancellationToken cancellationToken);

    /// <summary>Tenants of every run now in maintenance (failed, held, rolled back), newest first.</summary>
    Task<IReadOnlyList<FleetTenantRow>> InMaintenanceAsync(PlatformCaller caller, CancellationToken cancellationToken);

    Task<FleetResult> PlanAsync(PlatformCaller caller, FleetPlanBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Starts a planned run; a run over production databases is held for a second person (request <c>fleet_run</c>) and starts on approval.</summary>
    Task<FleetResult> StartAsync(PlatformCaller caller, Guid runId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<FleetResult> PauseAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Continues a paused or interrupted run; refused while its stop condition still holds (R-672).</summary>
    Task<FleetResult> ResumeAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<FleetResult> AbortAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Migrates a failed tenant again (same migrations, idempotent by checksum).</summary>
    Task<FleetResult> RetryAsync(PlatformCaller caller, Guid tenantRowId, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Keeps a failed tenant in maintenance on purpose (R-676).</summary>
    Task<FleetResult> HoldAsync(PlatformCaller caller, Guid tenantRowId, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Asks to restore a failed tenant's pre-migration backup (request <c>fleet_rollback</c>, R-674).</summary>
    Task<FleetResult> AskRollbackAsync(PlatformCaller caller, Guid tenantRowId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Asks to put a customer's database into maintenance or take it out (request <c>tenant_maintenance</c>, R-676).</summary>
    Task<FleetResult> AskMaintenanceAsync(PlatformCaller caller, string tenantCode, bool maintenance, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);
}
