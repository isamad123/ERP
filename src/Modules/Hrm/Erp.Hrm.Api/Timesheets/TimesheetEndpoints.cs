using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Attendance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Timesheets;

/// <summary>
/// Project timesheets (slice S1.90, FR-HRM-ATT-22): the caller's own weeks, sent weeks in the caller's data scope, who may book on a project, and the reports. The lists of clients, projects and
/// project tasks have their generated addresses. A week is decided in the approvals inbox like any other request.
/// </summary>
public static class TimesheetEndpoints
{
    private const string Sheets = "hrm.timesheets";
    private const string Projects = "hrm.timesheet_projects";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmTimesheetEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/my/timesheets/{day}", async (DateOnly day, [FromQuery] Guid? employmentId, IMyTimesheets s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(day, employmentId, ct).ConfigureAwait(false))), "catalog", Sheets, TimesheetPermissions.Create);
        Tag(app.MapPut("/api/hrm/my/timesheets/{day}", async (DateOnly day, TimesheetWrite body, IMyTimesheets s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(day, body, ct).ConfigureAwait(false))), "create", Sheets, TimesheetPermissions.Create);
        Tag(app.MapPost("/api/hrm/my/timesheets/{day}/correction", async (DateOnly day, TimesheetCorrection body, IMyTimesheets s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CorrectAsync(day, body, ct).ConfigureAwait(false))), "create", Sheets, TimesheetPermissions.Create);
        Tag(app.MapPost("/api/hrm/my/timesheets/{day}/give-up", async (DateOnly day, TimesheetOwn body, IMyTimesheets s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GiveUpAsync(day, body.EmploymentId, ct).ConfigureAwait(false))), "create", Sheets, TimesheetPermissions.Create);

        Tag(app.MapGet("/api/hrm/timesheets", async ([AsParameters] ListParameters p, ITimesheetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new TimesheetListQuery(p.CompanyId, p.Status, p.From, p.To, p.EmploymentId, p.Offset, p.Limit), ct).ConfigureAwait(false))), "catalog", Sheets, TimesheetPermissions.Read);
        Tag(app.MapGet("/api/hrm/timesheets/{id:guid}", async (Guid id, ITimesheetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Sheets, TimesheetPermissions.Read);
        Tag(app.MapGet("/api/hrm/timesheet-projects/{id:guid}/members", async (Guid id, ITimesheetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MembersAsync(id, ct).ConfigureAwait(false))), "record_action", Projects, TimesheetPermissions.ProjectsRead);
        Tag(app.MapPut("/api/hrm/timesheet-projects/{id:guid}/members", async (Guid id, TimesheetMembersWrite body, ITimesheetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetMembersAsync(id, body, ct).ConfigureAwait(false))), "record_action", Projects, TimesheetPermissions.ProjectsUpdate);
        Tag(app.MapGet("/api/hrm/timesheet-reports/{code}", async (string code, [AsParameters] ReportParameters p, ITimesheetReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code, new TimesheetReportQuery(p.CompanyId, p.From, p.To, p.By, p.Period, p.ProjectId, p.ClientId, p.NoClient, p.EmploymentId, p.Waiting, p.Offset, p.Limit), ct)
                .ConfigureAwait(false))), "catalog", Sheets, TimesheetPermissions.ReportsRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(Sheets).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);

    internal sealed class ListParameters
    {
        [FromQuery] public Guid? CompanyId { get; init; }

        [FromQuery] public string? Status { get; init; }

        [FromQuery] public DateOnly? From { get; init; }

        [FromQuery] public DateOnly? To { get; init; }

        [FromQuery] public Guid? EmploymentId { get; init; }

        [FromQuery] public int? Offset { get; init; }

        [FromQuery] public int? Limit { get; init; }
    }

    internal sealed class ReportParameters
    {
        [FromQuery] public Guid? CompanyId { get; init; }

        [FromQuery] public DateOnly? From { get; init; }

        [FromQuery] public DateOnly? To { get; init; }

        [FromQuery] public string? By { get; init; }

        [FromQuery] public string? Period { get; init; }

        [FromQuery] public Guid? ProjectId { get; init; }

        [FromQuery] public Guid? ClientId { get; init; }

        [FromQuery] public bool? NoClient { get; init; }

        [FromQuery] public Guid? EmploymentId { get; init; }

        [FromQuery] public bool? Waiting { get; init; }

        [FromQuery] public int? Offset { get; init; }

        [FromQuery] public int? Limit { get; init; }
    }
}
