using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

/// <summary>Asking to start a run over production databases (a reason for the second person), a rollback or maintenance on or off.</summary>
public sealed record FleetReasonBody(string? Reason);

public sealed record FleetMaintenanceBody(bool Maintenance, string? Reason);

public static partial class PlatformEndpoints
{
    /// <summary>
    /// The fleet dashboard and fleet releases (FR-ADM-PLT-05, FR-KRN-TEN-11; slice S1.63a Build item 4, R-677): reads need <c>platform.fleet.read</c>;
    /// plan, start, pause, resume, abort and the asks for maintenance and rollback need <c>platform.fleet.run</c>; retry and hold need
    /// <c>platform.fleet.retry</c>. A held start, maintenance change or rollback answers 202 with the request's id; another platform admin decides it on the
    /// requests page. Console hosts only, like every platform endpoint.
    /// </summary>
    private static void MapFleetEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.FleetRead;
        const string Run = PlatformPermissions.FleetRun;
        const string Retry = PlatformPermissions.FleetRetry;
        Signed(api.MapGet("/fleet", (IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.overview", ct: ct, run: async caller =>
            Results.Ok(await s.OverviewAsync(caller, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/fleet/databases", (string? q, string? filter, string? after, int? limit, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.databases", ct: ct, run: async caller =>
            Results.Ok(await s.DatabasesAsync(caller, q, filter, after, limit ?? 50, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/fleet/maintenance", (IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.maintenance", ct: ct, run: async caller =>
            Results.Ok(await s.InMaintenanceAsync(caller, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/fleet/runs", (string? before, int? limit, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.runs", ct: ct, run: async caller =>
            Results.Ok(await s.RunsAsync(caller, before, limit ?? 20, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/fleet/runs/{id:guid}", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.run", ct: ct, run: async caller =>
            await s.RunAsync(caller, id, ct).ConfigureAwait(false) is { } run ? Results.Ok(run) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapGet("/fleet/runs/{id:guid}/tenants", (Guid id, string? status, string? after, int? limit, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.fleet.run_tenants", ct: ct, run: async caller =>
            await s.RunTenantsAsync(caller, id, status, after, limit ?? 50, ct).ConfigureAwait(false) is { } page ? Results.Ok(page) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);

        Signed(api.MapPost("/fleet/runs", (FleetPlanBody body, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.plan", ct: ct, run: async caller =>
            FleetAnswer(await s.PlanAsync(caller, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Run);
        Signed(api.MapPost("/fleet/runs/{id:guid}/start", (Guid id, FleetReasonBody body, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.start", ct: ct, run: async caller =>
            FleetAnswer(await s.StartAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Run);
        Signed(api.MapPost("/fleet/runs/{id:guid}/pause", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.pause", ct: ct, run: async caller =>
            FleetAnswer(await s.PauseAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Run);
        Signed(api.MapPost("/fleet/runs/{id:guid}/resume", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.resume", ct: ct, run: async caller =>
            FleetAnswer(await s.ResumeAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Run);
        Signed(api.MapPost("/fleet/runs/{id:guid}/abort", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.abort", ct: ct, run: async caller =>
            FleetAnswer(await s.AbortAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Run);
        Signed(api.MapPost("/fleet/tenants/{id:guid}/retry", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Retry, "platform.fleet.retry", ct: ct, run: async caller =>
            FleetAnswer(await s.RetryAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Retry);
        Signed(api.MapPost("/fleet/tenants/{id:guid}/hold", (Guid id, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Retry, "platform.fleet.hold", ct: ct, run: async caller =>
            FleetAnswer(await s.HoldAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Retry);
        Signed(api.MapPost("/fleet/tenants/{id:guid}/rollback-request", (Guid id, FleetReasonBody body, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.rollback.ask", ct: ct, run: async caller =>
            FleetAnswer(await s.AskRollbackAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Run);
        Signed(api.MapPost("/customers/{code}/maintenance-request", (string code, FleetMaintenanceBody body, IPlatformFleet s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Run, "platform.fleet.maintenance.ask", ct: ct, run: async caller =>
            FleetAnswer(await s.AskMaintenanceAsync(caller, code, body.Maintenance, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Run);
    }

    /// <summary>Done: the run, the tenant or the held request's id. A refusal about the state of things is 409; a missing backup set-up 503; others 400.</summary>
    private static IResult FleetAnswer(FleetResult result, int okStatus) =>
        result.Done ? Results.Json(new { run = result.Run, tenant = result.Tenant, requestId = result.RequestId }, statusCode: result.RequestId is not null ? StatusCodes.Status202Accepted : okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(result.Error switch
        {
            FleetErrors.RunState or FleetErrors.TenantState or FleetErrors.Busy or FleetErrors.OpenRun or FleetErrors.CanaryFailed or FleetErrors.FailureLimit
                or PlatformErrors.TenantState or PlatformRequestErrors.AlreadyOpen => StatusCodes.Status409Conflict,
            PlatformErrors.BackupNotConfigured => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status400BadRequest,
        }, result.Error ?? PlatformErrors.InvalidRequest);
}
