using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Reports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Reports;

/// <summary>
/// The report catalogue and the standard HR reports (slice S1.51a; FR-HRM-RPT-02, RPT-04): <c>/api/hrm/report-catalogue</c> lists the standard reports (HR, attendance, leave and payroll) the caller
/// may open, and <c>/api/hrm/hr-reports/{code}</c> runs one HR report with its filters, totals and a page of rows. The permission opens the endpoint; the data scope of the caller's grant on the table
/// behind the report decides which people appear, and field security which personal fields. Answers are as for the person endpoints.
/// </summary>
public static class HrReportEndpoints
{
    private const string Resource = "hrm.employments";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmHrReportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/report-catalogue", async (IHrReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(ct).ConfigureAwait(false))));
        Tag(app.MapGet("/api/hrm/hr-reports/{code}", async (string code, [AsParameters] HrReportParameters p, IHrReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code, p.ToQuery(), p.Limit, p.Offset, ct).ConfigureAwait(false))));
        Tag(app.MapPost("/api/hrm/report-catalogue/{code}/clone", async (string code, ReportCloneRequest body, IReportCloneService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloneAsync(code, body, ct).ConfigureAwait(false)))); // S1.69d item 20 (FR-HRM-RPT-03): into the caller's own saved views
        Tag(app.MapGet("/api/hrm/hr-dashboard", async ([AsParameters] HrReportParameters p, IHrDashboardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DashboardAsync(p.ToQuery(), ct).ConfigureAwait(false))));
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint) =>
        endpoint.WithTags(Resource).WithMetadata(new HrmEndpointMetadata("catalog", Resource, HrReportPermissions.Read), Core);

    /// <summary>The query string of a report: the filters of <see cref="HrReportQuery"/> plus the page.</summary>
    internal sealed class HrReportParameters
    {
        public Guid? CompanyId { get; init; }

        public DateOnly? AsOf { get; init; }

        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public int? Days { get; init; }

        public Guid? UnitId { get; init; }

        public Guid? BranchId { get; init; }

        public Guid? LocationId { get; init; }

        public Guid? GradeId { get; init; }

        public Guid? EmploymentId { get; init; }

        public string? Search { get; init; }

        public string? Status { get; init; }

        public string? Kind { get; init; }

        public string? GroupBy { get; init; }

        public string? Gender { get; init; }

        public int? AgeFrom { get; init; }

        public int? AgeTo { get; init; }

        public int? Limit { get; init; }

        public int? Offset { get; init; }

        public HrReportQuery ToQuery() => new()
        {
            CompanyId = CompanyId, AsOf = AsOf, From = From, To = To, Days = Days, UnitId = UnitId, BranchId = BranchId, LocationId = LocationId, GradeId = GradeId, EmploymentId = EmploymentId,
            Search = Search, Status = Status, Kind = Kind, GroupBy = GroupBy, Gender = Gender, AgeFrom = AgeFrom, AgeTo = AgeTo,
        };
    }
}
