using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>
/// The report schedule administration API (slice S1.74b2, FR-ADM-OPS-10, R-1523), under <c>/api/itg/scheduled-reports</c>: every schedule with its owner, recipients and failures, the runs of one schedule,
/// the failure list, create, change, pause, resume and end. All of it needs <see cref="ReportSchedulePermissions.Manage"/>; the customer comes from the host. Error titles are localization keys.
/// </summary>
public static class ReportScheduleEndpoints
{
    private const string Resource = "itg.report_schedules";

    public static IEndpointRouteBuilder MapReportScheduleEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/scheduled-reports").WithTags(Resource);

        Tag(g.MapGet("/", ([FromQuery] string? status, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(status, ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapGet("/failures", ([FromQuery] int? limit, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.FailuresAsync(limit ?? 50, ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/", (ReportScheduleRequest body, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Json(await s.CreateAsync(body, ct).ConfigureAwait(false), statusCode: StatusCodes.Status201Created))), "create");
        Tag(g.MapGet("/{id:guid}", (Guid id, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPut("/{id:guid}", (Guid id, ReportScheduleRequest body, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ChangeAsync(id, body, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPost("/{id:guid}/pause", (Guid id, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.PauseAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPost("/{id:guid}/resume", (Guid id, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ResumeAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}/runs", (Guid id, [FromQuery] int? limit, IReportScheduleService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.RunsAsync(id, limit ?? 50, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapDelete("/{id:guid}", (Guid id, IReportScheduleService s, CancellationToken ct) => RunAsync(async () =>
        {
            await s.EndAsync(id, ct).ConfigureAwait(false);
            return Results.NoContent();
        })), "record_action");
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ReportScheduleException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind) => endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, ReportSchedulePermissions.Manage));
}
