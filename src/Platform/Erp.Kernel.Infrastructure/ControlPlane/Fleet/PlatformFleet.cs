using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

/// <summary>The console's fleet dashboard and actions (slice S1.63a Build item 4) over <see cref="FleetService"/>; work runs in the host's background (R-670).</summary>
public sealed class PlatformFleet(FleetService fleet) : IPlatformFleet
{
    public Task<FleetOverview> OverviewAsync(PlatformCaller caller, CancellationToken cancellationToken) => fleet.Reads.OverviewAsync(cancellationToken);

    public Task<FleetDatabasePage> DatabasesAsync(PlatformCaller caller, string? search, string? filter, string? after, int limit, CancellationToken cancellationToken) =>
        fleet.Reads.DatabasesAsync(search, filter, after, limit, cancellationToken);

    public Task<FleetRunPage> RunsAsync(PlatformCaller caller, string? before, int limit, CancellationToken cancellationToken) => fleet.Reads.RunsAsync(before, limit, cancellationToken);

    public Task<FleetRunRow?> RunAsync(PlatformCaller caller, Guid runId, CancellationToken cancellationToken) => fleet.Reads.RunAsync(runId, cancellationToken);

    public Task<FleetTenantPage?> RunTenantsAsync(PlatformCaller caller, Guid runId, string? status, string? after, int limit, CancellationToken cancellationToken) =>
        fleet.Reads.RunTenantsAsync(runId, status, after, limit, cancellationToken);

    public Task<IReadOnlyList<FleetTenantRow>> InMaintenanceAsync(PlatformCaller caller, CancellationToken cancellationToken) => fleet.Reads.InMaintenanceAsync(cancellationToken);

    public Task<FleetResult> PlanAsync(PlatformCaller caller, FleetPlanBody body, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.PlanAsync(Actor(caller), body, request, cancellationToken);

    public Task<FleetResult> StartAsync(PlatformCaller caller, Guid runId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.StartAsync(Actor(caller), runId, reason, request, cancellationToken);

    public Task<FleetResult> PauseAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.PauseAsync(Actor(caller), runId, request, cancellationToken);

    public Task<FleetResult> ResumeAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.ResumeAsync(Actor(caller), runId, request, cancellationToken);

    public Task<FleetResult> AbortAsync(PlatformCaller caller, Guid runId, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.AbortAsync(Actor(caller), runId, request, cancellationToken);

    public Task<FleetResult> RetryAsync(PlatformCaller caller, Guid tenantRowId, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.RetryAsync(Actor(caller), tenantRowId, request, cancellationToken);

    public Task<FleetResult> HoldAsync(PlatformCaller caller, Guid tenantRowId, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.HoldAsync(Actor(caller), tenantRowId, request, cancellationToken);

    public Task<FleetResult> AskRollbackAsync(PlatformCaller caller, Guid tenantRowId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.AskRollbackAsync(Actor(caller), tenantRowId, reason, request, cancellationToken);

    public Task<FleetResult> AskMaintenanceAsync(PlatformCaller caller, string tenantCode, bool maintenance, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        fleet.AskMaintenanceAsync(Actor(caller), tenantCode, maintenance, reason, request, cancellationToken);

    private static PlatformActor Actor(PlatformCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return new PlatformActor(caller.UserId, caller.Email, caller.Role);
    }
}
