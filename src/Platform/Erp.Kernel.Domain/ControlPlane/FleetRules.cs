namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>A customer database a fleet run may migrate: its row in cp.tenant_databases with what the planner orders it by.</summary>
public sealed record FleetCandidate(Guid DatabaseId, string TenantCode, string EnvType, string Cluster, bool Flagged);

/// <summary>
/// What the operator asked for: customers named as canaries, whether flagged databases are canaries too, the batch size, the failure limit in percent
/// (exact decimal, no default) and how many tenants are migrated at once (no default; R-671).
/// </summary>
public sealed record FleetPlanRequest(IReadOnlyCollection<string> CanaryCodes, bool FlaggedCanaries, int BatchSize, decimal? FailureLimitPercent, int? MaxParallel);

/// <summary>One batch of a plan. Canary batches come first.</summary>
public sealed record FleetBatch(int No, bool Canary, IReadOnlyList<Guid> Databases);

/// <summary>A tenant row of a run as the stop rules read it.</summary>
public sealed record FleetTenantState(int BatchNo, bool IsCanary, string Status, string? Resolution);

/// <summary>Statuses of a fleet run (<c>cp.fleet_runs.status</c>).</summary>
public static class FleetRunStatuses
{
    public const string Planned = "planned";
    public const string Approval = "approval";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Aborted = "aborted";
}

/// <summary>Statuses of a tenant in a fleet run (<c>cp.fleet_run_tenants.status</c>).</summary>
public static class FleetTenantStatuses
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Maintenance = "maintenance";
    public const string Skipped = "skipped";
}

/// <summary>Why a run stopped (<c>cp.fleet_runs.stop_reason</c>).</summary>
public static class FleetStopReasons
{
    public const string CanaryFailed = "canary_failed";
    public const string FailureLimit = "failure_limit";
    public const string Paused = "paused";
    public const string Aborted = "aborted";
}

/// <summary>Error keys of fleet operations (texts in the console's lazy catalogue).</summary>
public static class FleetErrors
{
    public const string LimitRequired = "errors.platform.fleet_limit_required";
    public const string ParallelRequired = "errors.platform.fleet_parallel_required";
    public const string BatchSize = "errors.platform.fleet_batch_size";
    public const string NothingToMigrate = "errors.platform.fleet_nothing_to_migrate";
    public const string UnknownCanary = "errors.platform.fleet_unknown_canary";
    public const string RunState = "errors.platform.fleet_run_state";
    public const string TenantState = "errors.platform.fleet_tenant_state";
    public const string CanaryFailed = "errors.platform.fleet_canary_failed";
    public const string FailureLimit = "errors.platform.fleet_failure_limit";
    public const string Busy = "errors.platform.fleet_busy";
    public const string NoBackup = "errors.platform.fleet_no_backup";
    public const string OpenRun = "errors.platform.fleet_open_run";
}

/// <summary>
/// The pure rules of a fleet release (FR-KRN-TEN-11; slice S1.63a Build item 2; rulings R-671, R-672). Batches: canaries (the named customers and,
/// when asked, every flagged database) first, non-production before production, then by code; the rest by environment (non-production first),
/// cluster and code. Stop: a failed canary stops the run before any non-canary tenant unless the run says to continue; after each batch the run
/// stops when failed × 100 &gt; limit × finished over the whole run. A tenant released from maintenance by two people (resolution
/// <c>released</c>) no longer counts as failed.
/// </summary>
public static class FleetRules
{
    public const int MaxBatchSize = 500;
    public const int MaxParallel = 32;

    /// <summary>The error key of an incomplete request, or null. The limit and the parallelism have no default (R-671).</summary>
    public static string? Validate(FleetPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FailureLimitPercent is not { } limit || limit < 0m || limit > 100m || decimal.Round(limit, 6) != limit)
        {
            return FleetErrors.LimitRequired;
        }

        if (request.MaxParallel is not (>= 1 and <= MaxParallel))
        {
            return FleetErrors.ParallelRequired;
        }

        return request.BatchSize is < 1 or > MaxBatchSize ? FleetErrors.BatchSize : null;
    }

    /// <summary>Builds the batches; every candidate is in exactly one batch.</summary>
    public static IReadOnlyList<FleetBatch> Plan(IEnumerable<FleetCandidate> candidates, FleetPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(request);
        var named = new HashSet<string>(request.CanaryCodes, StringComparer.Ordinal);
        var all = candidates.DistinctBy(c => c.DatabaseId).ToList();
        bool IsCanary(FleetCandidate c) => named.Contains(c.TenantCode) || (request.FlaggedCanaries && c.Flagged);

        var canaries = all.Where(IsCanary)
            .OrderBy(c => IsProduction(c.EnvType)).ThenBy(c => c.TenantCode, StringComparer.Ordinal).ThenBy(c => c.EnvType, StringComparer.Ordinal).ToList();
        var rest = all.Where(c => !IsCanary(c))
            .OrderBy(c => IsProduction(c.EnvType)).ThenBy(c => c.Cluster, StringComparer.Ordinal).ThenBy(c => c.TenantCode, StringComparer.Ordinal).ThenBy(c => c.EnvType, StringComparer.Ordinal).ToList();
        var batches = new List<FleetBatch>();
        foreach (var chunk in canaries.Chunk(request.BatchSize))
        {
            batches.Add(new FleetBatch(batches.Count + 1, true, [.. chunk.Select(c => c.DatabaseId)]));
        }

        foreach (var chunk in rest.Chunk(request.BatchSize))
        {
            batches.Add(new FleetBatch(batches.Count + 1, false, [.. chunk.Select(c => c.DatabaseId)]));
        }

        return batches;
    }

    /// <summary>True when the run has reached its failure limit: failed × 100 &gt; limit × finished (exact decimal; zero finished never stops).</summary>
    public static bool ExceedsLimit(int failed, int finished, decimal limitPercent) =>
        finished > 0 && failed * 100m > limitPercent * finished;

    /// <summary>
    /// The reason the run must stop now, or null. Called after each batch and before a resume: a resume is refused while the condition still holds
    /// (ruling R-672: retry the failed tenant until it succeeds, or abort).
    /// </summary>
    public static string? StopReason(IReadOnlyCollection<FleetTenantState> tenants, bool continueOnCanaryFailure, decimal limitPercent)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        if (!continueOnCanaryFailure && tenants.Any(t => t.IsCanary && IsFailed(t)))
        {
            return FleetStopReasons.CanaryFailed;
        }

        var finished = tenants.Count(t => t.Status is FleetTenantStatuses.Succeeded or FleetTenantStatuses.Failed or FleetTenantStatuses.Maintenance);
        return ExceedsLimit(tenants.Count(IsFailed), finished, limitPercent) ? FleetStopReasons.FailureLimit : null;
    }

    /// <summary>A failure that counts: failed or in maintenance, unless two people released it.</summary>
    public static bool IsFailed(FleetTenantState tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return tenant.Status is FleetTenantStatuses.Failed or FleetTenantStatuses.Maintenance && tenant.Resolution != "released";
    }

    /// <summary>The error key that answers a refused resume for <paramref name="stopReason"/>.</summary>
    public static string ResumeRefusal(string stopReason) =>
        stopReason == FleetStopReasons.CanaryFailed ? FleetErrors.CanaryFailed : FleetErrors.FailureLimit;

    public static bool IsProduction(string envType) => string.Equals(envType, "production", StringComparison.Ordinal);
}
