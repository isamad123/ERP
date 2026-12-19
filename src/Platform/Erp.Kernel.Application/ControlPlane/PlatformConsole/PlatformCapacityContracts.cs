namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>One cluster's load as last measured (S1.74b, FR-ADM-PLT-08, R-1513): counts and sizes only.</summary>
public sealed record PlatformClusterCapacity(string Name, string Region, string Status, int Databases, int MaxDatabases, long SizeBytes, int JobsQueued, int JobsFailed24h);

/// <summary>One customer database's measured figures: size, queued job runs, failed runs in 24 hours and the age of the oldest queued run.</summary>
public sealed record PlatformTenantStat(string Customer, string Cluster, string Region, string Status, long? SizeBytes, int? JobsQueued, int? JobsFailed24h, int? OldestQueuedMinutes, DateTimeOffset? MeasuredAt);

/// <summary>A customer on a cluster that is full, draining or nearly so, with the active clusters of its region that have room (move planning).</summary>
public sealed record PlatformMoveCandidate(string Customer, string FromCluster, string Reason, long? SizeBytes, IReadOnlyList<string> Targets);

/// <summary>A condition worth the operator's attention: a code, what it is about and a count. Never a customer value.</summary>
public sealed record PlatformCapacityAlert(string Code, string Subject, int Count);

public sealed record PlatformCapacityView(DateTimeOffset? MeasuredAt, int Unmeasured, IReadOnlyList<PlatformClusterCapacity> Clusters, IReadOnlyList<PlatformTenantStat> Largest,
    IReadOnlyList<PlatformTenantStat> Slow, IReadOnlyList<PlatformMoveCandidate> MoveCandidates, IReadOnlyList<PlatformCapacityAlert> Alerts);

/// <summary>A pack version and how many customer databases run it (S1.74b, FR-ADM-PLT-06).</summary>
public sealed record PlatformPackVersionRow(string Version, DateTimeOffset? ReleasedAt, string? CompatibleFrom, bool Published, IReadOnlyList<string> Customers);

public sealed record PlatformPackRow(string PackId, string Kind, string LatestVersion, int Customers, IReadOnlyList<PlatformPackVersionRow> Versions);

public sealed record PlatformTenantReportOutcome(string Customer, bool Ok, int Packs, string? Error);

/// <summary>The vendor console's capacity and pack-catalogue views (S1.74b, R-1512, R-1513). Figures come from the tenant report, never from a customer at request time.</summary>
public interface IPlatformCapacity
{
    Task<PlatformCapacityView> CapacityAsync(PlatformCaller caller, int slowMinutes, int top, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformPackRow>> PacksAsync(PlatformCaller caller, string? packId, CancellationToken cancellationToken);

    /// <summary>Measures every customer database (or one) now and records the figures and the installed packs.</summary>
    Task<IReadOnlyList<PlatformTenantReportOutcome>> RefreshAsync(PlatformCaller caller, string? customer, CancellationToken cancellationToken);
}
