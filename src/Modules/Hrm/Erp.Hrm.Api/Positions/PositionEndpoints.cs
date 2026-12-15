using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Positions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Positions;

/// <summary>
/// The HR position endpoints (slice S1.22a, FR-HRM-POS-01, -02): create, change from a date, close, holders, the planning model, and
/// the request for a strength exception. Reads of the rows stay the generated <c>/api/hrm/positions</c> (with <c>asOf</c>),
/// <c>/api/hrm/grades</c>, <c>/api/hrm/headcount-budgets</c> and <c>/api/hrm/strength-exceptions</c>; grades and budgets keep their
/// generated writes, positions and exceptions are written here. Answers are as for the person endpoints.
/// </summary>
public static class PositionEndpoints
{
    private const string Positions = "hrm.positions";
    private const string Exceptions = "hrm.strength_exceptions";
    private const string Jobs = "hrm.jobs";
    private const string Restructures = "hrm.restructures";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmPositionEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapPost("/api/hrm/positions", async (PositionCreateRequest body, IPositionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Positions, PositionPermissions.PositionsCreate);
        Tag(app.MapPost("/api/hrm/positions/{id:guid}/changes", async (Guid id, PositionChangeRequest body, IPositionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsUpdate);
        Tag(app.MapPost("/api/hrm/positions/{id:guid}/close", async (Guid id, PositionCloseRequest body, IPositionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, body, ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsClose);
        Tag(app.MapGet("/api/hrm/positions/{id:guid}/holders", async (Guid id, [FromQuery] DateOnly? asOf, IPositionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HoldersAsync(id, asOf, ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapGet("/api/hrm/org-model", async (IPositionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OrgModelsAsync(ct).ConfigureAwait(false))), "catalog", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapPost("/api/hrm/strength-exceptions", async (StrengthExceptionRequest body, IStrengthExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestAsync(body, ct).ConfigureAwait(false))), "create", Exceptions, PositionPermissions.ExceptionsCreate);

        // The job catalogue (slice S1.73a instalment 2, FR-HRM-POS-07, R-960): reads of the rows stay generated (/api/hrm/jobs, /api/hrm/job-versions).
        Tag(app.MapPost("/api/hrm/jobs", async (JobCreateRequest body, IJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Jobs, PositionPermissions.JobsCreate);
        Tag(app.MapPost("/api/hrm/jobs/{id:guid}/versions", async (Guid id, JobVersionRequest body, IJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", Jobs, PositionPermissions.JobsUpdate);
        Tag(app.MapPost("/api/hrm/jobs/{id:guid}/status", async (Guid id, JobStatusRequest body, IJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetStatusAsync(id, body, ct).ConfigureAwait(false))), "record_action", Jobs, PositionPermissions.JobsUpdate);
        Tag(app.MapGet("/api/hrm/jobs/{id:guid}/description", async (Guid id, [FromQuery] DateOnly? asOf, IJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DescriptionAsync(id, asOf, ct).ConfigureAwait(false))), "record_action", Jobs, PositionPermissions.JobsRead);
        Tag(app.MapGet("/api/hrm/jobs/{id:guid}/positions", async (Guid id, [FromQuery] DateOnly? asOf, IJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PositionsAsync(id, asOf, ct).ConfigureAwait(false))), "record_action", Jobs, PositionPermissions.JobsRead);

        // The restructure tool (slice S1.73a instalment 2, FR-HRM-POS-05, R-959): a draft of steps, its impact, approval and one atomic publish.
        Tag(app.MapPost("/api/hrm/restructures", async (RestructureCreateRequest body, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Restructures, PositionPermissions.RestructuresCreate);
        Tag(app.MapPut("/api/hrm/restructures/{id:guid}/steps", async (Guid id, RestructureStepsRequest body, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReplaceStepsAsync(id, body, ct).ConfigureAwait(false))), "record_action", Restructures, PositionPermissions.RestructuresCreate);
        Tag(app.MapGet("/api/hrm/restructures/{id:guid}/impact", async (Guid id, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ImpactAsync(id, ct).ConfigureAwait(false))), "record_action", Restructures, PositionPermissions.PositionsRead);
        Tag(app.MapPost("/api/hrm/restructures/{id:guid}/submit", async (Guid id, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, ct).ConfigureAwait(false))), "record_action", Restructures, PositionPermissions.RestructuresCreate);
        Tag(app.MapPost("/api/hrm/restructures/{id:guid}/cancel", async (Guid id, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, ct).ConfigureAwait(false))), "record_action", Restructures, PositionPermissions.RestructuresCreate);
        Tag(app.MapPost("/api/hrm/restructures/{id:guid}/publish", async (Guid id, IRestructureService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(id, ct).ConfigureAwait(false))), "record_action", Restructures, PositionPermissions.RestructuresPublish);

        // Strength report and org chart (slice S1.22b, FR-HRM-POS-03, -04): reads of the caller's data scope, under hrm.positions.read.
        Tag(app.MapGet("/api/hrm/strength-report", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? asOf, [FromQuery] string? groupBy, [FromQuery] Guid? unitId, [FromQuery] Guid? gradeId, [FromQuery] Guid? locationId, IStrengthReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(Strength(companyId, asOf, groupBy, unitId, gradeId, locationId), ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapGet("/api/hrm/strength-report/drill", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? asOf, [FromQuery] Guid? unitId, [FromQuery] Guid? gradeId, [FromQuery] Guid? locationId, IStrengthReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DrillAsync(Strength(companyId, asOf, null, unitId, gradeId, locationId), ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapGet("/api/hrm/strength-report/export", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? asOf, [FromQuery] string? groupBy, [FromQuery] Guid? unitId, [FromQuery] Guid? gradeId, [FromQuery] Guid? locationId, IStrengthReportService s, CancellationToken ct) =>
            File(await s.ExportAsync(Strength(companyId, asOf, groupBy, unitId, gradeId, locationId), ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapGet("/api/hrm/org-chart", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? asOf, [FromQuery] Guid? unitId, [FromQuery] Guid? locationId, IOrgChartService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChartAsync(new OrgChartQuery(companyId, asOf, unitId, locationId), ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        Tag(app.MapPost("/api/hrm/org-chart/export", async (ChartExportRequest body, IOrgChartService s, CancellationToken ct) =>
            File(await s.ExportAsync(body, ct).ConfigureAwait(false))), "record_action", Positions, PositionPermissions.PositionsRead);
        return app;
    }

    private static StrengthQuery Strength(Guid? companyId, DateOnly? asOf, string? groupBy, Guid? unitId, Guid? gradeId, Guid? locationId) =>
        new(companyId, asOf, string.IsNullOrWhiteSpace(groupBy) ? null : groupBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), unitId, gradeId, locationId);

    /// <summary>A finished export is sent as a file; any other outcome is answered as the person endpoints do.</summary>
    private static IResult File(PeopleResult result) =>
        result is { Outcome: PeopleOutcome.Done, Body: ExportedFile file }
            ? Results.File(file.Content, file.ContentType, file.FileName)
            : PersonEndpoints.Answer(result);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
