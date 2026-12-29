using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Leave;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Leave;

/// <summary>
/// The leave engine endpoints of slice S1.32a: create and change leave types, post and reverse ledger entries, an employment's balances as of a
/// date (HR, within the data scope), the signed-in employee's own balances (the employment comes from the token), and the recompute report.
/// Reads of the rows stay the generated <c>/api/hrm/leave-types</c> and <c>/api/hrm/leave-ledger</c> (their generated writes are closed). S1.32b adds
/// leave requests (preview, apply, draft change, submit, cancel, change of approved leave, details), the year-end's confirm and roll back, and the
/// leave side of a transfer; reads of requests, their days and year-end runs stay generated.
/// Answers are as for the person endpoints.
/// </summary>
public static class LeaveEndpoints
{
    private const string Types = "hrm.leave_types";
    private const string Ledger = "hrm.leave_ledger";
    private const string Employments = "hrm.employments";
    private const string Requests = "hrm.leave_requests";
    private const string YearEnds = "hrm.leave_year_end_runs";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmLeaveEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapPost("/api/hrm/leave-types", async (LeaveTypeRequest body, ILeaveTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Types, LeavePermissions.TypesCreate);
        Tag(app.MapPut("/api/hrm/leave-types/{id:guid}", async (Guid id, LeaveTypeRequest body, ILeaveTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Types, LeavePermissions.TypesUpdate);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/leave-ledger", async (Guid id, LeavePostRequest body, ILeaveLedgerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PostAsync(id, body, ct).ConfigureAwait(false))), "record_action", Employments, LeavePermissions.LedgerPost);
        Tag(app.MapPost("/api/hrm/leave-ledger/{id:guid}/reverse", async (Guid id, LeaveReverseRequest body, ILeaveLedgerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReverseAsync(id, body, ct).ConfigureAwait(false))), "record_action", Ledger, LeavePermissions.LedgerPost);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/leave-balances", async (Guid id, [FromQuery] DateOnly? asOf, [FromQuery] Guid? leaveTypeId, ILeaveLedgerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BalancesAsync(id, asOf, leaveTypeId, ct).ConfigureAwait(false))), "record_action", Employments, LeavePermissions.LedgerRead);
        Tag(app.MapGet("/api/hrm/my/leave-balances", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? asOf, [FromQuery] Guid? leaveTypeId, ILeaveLedgerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyBalancesAsync(companyId, asOf, leaveTypeId, ct).ConfigureAwait(false))), "catalog", Ledger, LeavePermissions.LedgerRead);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/leave-recompute", async (Guid id, [FromQuery] Guid? leaveTypeId, ILeaveRecomputeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecomputeAsync(id, leaveTypeId, ct).ConfigureAwait(false))), "record_action", Employments, LeavePermissions.Recompute);

        // S1.32b: requests (FR-HRM-LVE-04 to -06, -16), year-end (LVE-11) and the leave side of transfers (FR-XM-30).
        Tag(app.MapPost("/api/hrm/leave-requests/preview", async (LeaveRequestInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsCreate);
        Tag(app.MapPost("/api/hrm/leave-requests", async (LeaveRequestInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Requests, LeavePermissions.RequestsCreate);
        Tag(app.MapPut("/api/hrm/leave-requests/{id:guid}/draft", async (Guid id, LeaveRequestInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsUpdate);
        Tag(app.MapPost("/api/hrm/leave-requests/{id:guid}/submit", async (Guid id, LeaveSubmitInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsUpdate);
        Tag(app.MapPost("/api/hrm/leave-requests/{id:guid}/cancel", async (Guid id, LeaveCancelInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsCancel);
        Tag(app.MapPost("/api/hrm/leave-requests/{id:guid}/change", async (Guid id, LeaveRequestInput body, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsUpdate);
        Tag(app.MapGet("/api/hrm/leave-requests/{id:guid}/details", async (Guid id, ILeaveRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DetailsAsync(id, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsRead);
        // S1.33a: the team calendar and the coverage warning of an approval card (FR-HRM-LVE-05, -15); reads, under the permission to read requests and its data scope.
        Tag(app.MapGet("/api/hrm/leave-calendar", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? unitId, [FromQuery] Guid? leaveTypeId, [FromQuery] int? limit, [FromQuery] int? offset, ILeaveCalendarService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CalendarAsync(new LeaveCalendarQuery(companyId, from, to, unitId, leaveTypeId, limit, offset), ct).ConfigureAwait(false))), "catalog", Requests, LeavePermissions.RequestsRead);
        Tag(app.MapGet("/api/hrm/leave-requests/{id:guid}/coverage", async (Guid id, ILeaveCalendarService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CoverageAsync(id, ct).ConfigureAwait(false))), "record_action", Requests, LeavePermissions.RequestsRead);
        // S1.68b (R-1070): the person's own leave summary and history for the phone, one answer per screen (MUX-09); also usable by the web.
        Tag(app.MapGet("/api/hrm/me/leave/summary", async ([FromQuery] Guid? employmentId, IMyLeaveService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(employmentId, ct).ConfigureAwait(false))), "catalog", Ledger, LeavePermissions.LedgerRead);
        Tag(app.MapGet("/api/hrm/me/leave/requests", async ([FromQuery] Guid? employmentId, [FromQuery] string? status, [FromQuery] Guid? leaveTypeId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] int? limit, [FromQuery] int? offset, IMyLeaveService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestsAsync(new MyLeaveRequestsQuery(employmentId, status, leaveTypeId, from, to, limit, offset), ct).ConfigureAwait(false))), "catalog", Requests, LeavePermissions.RequestsRead);
        Tag(app.MapPost("/api/hrm/leave-year-end-runs/{id:guid}/confirm", async (Guid id, LeaveYearEndDecision body, ILeaveYearEndService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ConfirmAsync(id, body, ct).ConfigureAwait(false))), "record_action", YearEnds, LeavePermissions.YearEndConfirm);
        Tag(app.MapPost("/api/hrm/leave-year-end-runs/{id:guid}/rollback", async (Guid id, LeaveYearEndDecision body, ILeaveYearEndService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RollbackAsync(id, body, ct).ConfigureAwait(false))), "record_action", YearEnds, LeavePermissions.YearEndConfirm);
        // CR-230 (R-3231): the leave jobs of one company, started and followed with the leave right itself; the job centre keeps its own rights.
        Tag(app.MapPost("/api/hrm/leave-year-end-runs/prepare", async (LeaveYearEndPrepare body, ILeaveRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PrepareYearEndAsync(body, ct).ConfigureAwait(false))), "create", YearEnds, LeavePermissions.YearEndConfirm);
        Tag(app.MapGet("/api/hrm/leave-year-end-runs/preparations/{id:guid}", async (Guid id, ILeaveRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreparationAsync(id, ct).ConfigureAwait(false))), "record_action", YearEnds, LeavePermissions.YearEndConfirm);
        Tag(app.MapPost("/api/hrm/leave-postings", async (LeavePostingsStart body, ILeaveRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PostDueAsync(body, ct).ConfigureAwait(false))), "create", Ledger, LeavePermissions.LedgerPost);
        Tag(app.MapGet("/api/hrm/leave-postings/{id:guid}", async (Guid id, ILeaveRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PostingsAsync(id, ct).ConfigureAwait(false))), "record_action", Ledger, LeavePermissions.LedgerPost);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/leave-transfer", async (Guid id, ILeaveTransferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Employments, LeavePermissions.LedgerRead);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/leave-transfer", async (Guid id, LeaveTransferMapInput body, ILeaveTransferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MapAsync(id, body, ct).ConfigureAwait(false))), "record_action", Employments, LeavePermissions.LedgerPost);
        // S1.33b: the standard leave reports (FR-HRM-LVE-10, FR-HRM-RPT-05); the permission opens them, the data scope of the caller's grants decides the rows.
        Tag(app.MapGet("/api/hrm/leave/reports", async (ILeaveReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(ct).ConfigureAwait(false))), "catalog", Ledger, LeavePermissions.ReportsRead);
        // R-199, R-502: the value of unused leave, one row per person under the balance summary's filters; amounts need the salary class.
        Tag(app.MapGet("/api/hrm/leave/liability", async ([AsParameters] LeaveReportParameters p, ILeaveLiabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(p.ToQuery(), p.Limit, p.Offset, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Ledger, LeavePermissions.ReportsRead);
        Tag(app.MapGet("/api/hrm/leave/reports/{code}", async (string code, [AsParameters] LeaveReportParameters p, ILeaveReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code, p.ToQuery(), p.Limit, p.Offset, ct).ConfigureAwait(false))), "catalog", Ledger, LeavePermissions.ReportsRead);
        return app;
    }

    /// <summary>The query string of a leave report: the filters of <see cref="LeaveReportQuery"/> plus the page.</summary>
    internal sealed class LeaveReportParameters
    {
        public Guid? CompanyId { get; init; }

        public Guid? UnitId { get; init; }

        public Guid? EmploymentId { get; init; }

        public Guid? LeaveTypeId { get; init; }

        public int? LeaveYear { get; init; }

        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public string? Search { get; init; }

        public string? Status { get; init; }

        public int? Limit { get; init; }

        public int? Offset { get; init; }

        public LeaveReportQuery ToQuery() => new()
        {
            CompanyId = CompanyId, UnitId = UnitId, EmploymentId = EmploymentId, LeaveTypeId = LeaveTypeId, LeaveYear = LeaveYear, From = From, To = To, Search = Search, Status = Status,
        };
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
