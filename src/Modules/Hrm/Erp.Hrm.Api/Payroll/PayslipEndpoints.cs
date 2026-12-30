using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Payroll;

/// <summary>
/// The payslip and payroll report endpoints of slice S1.40b (FR-HRM-PAY-28, -29, FR-HRM-SSP-01, GHR-06): make the payslips of a finalized run, see a run's generation and notice status, an employee's
/// own payslips and downloads (the stored PDF and the password-protected copy), the slip password, resend, and the reports of a run. The generated reads of the payslip tables are closed; a person's own
/// payslips need no permission (the employment is the signed-in user's), every other read needs <c>hrm.pay.payslip.read_all</c> and the data scope. Answers are as for the person endpoints.
/// </summary>
public static class PayslipEndpoints
{
    private const string Slips = "hrm.payslips";
    private const string Reports = "hrm.pay_results";
    private const string PayResultsRead = "hrm.pay_results.read";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmPayslipEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapPost("/api/hrm/pay-runs/{id:guid}/payslips", async (Guid id, PayslipGenerateRequest? body, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(id, body ?? new PayslipGenerateRequest(), ct).ConfigureAwait(false))), "record_action", Slips, PayslipPermissions.Generate);
        Tag(app.MapGet("/api/hrm/pay-runs/{id:guid}/payslips", async (Guid id, [FromQuery] int? limit, [FromQuery] int? offset, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunStatusAsync(id, limit ?? 100, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Slips, PayslipPermissions.ReadAll);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/payslips", async (Guid id, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OfEmploymentAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Slips, PayslipPermissions.ReadAll);
        Tag(app.MapGet("/api/hrm/payslips/{id:guid}", async (Guid id, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "record_action", Slips, PayResultsRead); // S1.61a
        Tag(app.MapGet("/api/hrm/payslips/{id:guid}/file", async (Guid id, [FromQuery(Name = "protected")] bool? protectedCopy, IPayslipService s, CancellationToken ct) =>
        {
            var result = await s.FileAsync(id, protectedCopy ?? false, ct).ConfigureAwait(false);
            return result.Body is PayslipFile file ? Results.File(file.Content, "application/pdf", file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "record_action", Slips, PayResultsRead); // S1.61a
        Tag(app.MapPost("/api/hrm/payslips/{id:guid}/resend", async (Guid id, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResendAsync(id, ct).ConfigureAwait(false))), "record_action", Slips, PayslipPermissions.Resend);
        Tag(app.MapGet("/api/hrm/my/payslips", async (IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "catalog", Slips, PayResultsRead); // the net of every slip (review S1.61a M1)
        // S1.68d (R-1210): the phone's pay summary in one answer, own employment only, behind the same phone gate as the payslips (a fresh step-up on a phone).
        Tag(app.MapGet("/api/hrm/me/pay/summary", async ([FromQuery] Guid? employmentId, [FromQuery] Guid? payslipId, IMyPayService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(employmentId, payslipId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Slips, PayResultsRead);
        Tag(app.MapGet("/api/hrm/my/payslip-password", async (IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PasswordStatusAsync(ct).ConfigureAwait(false))).OpenToLeavers(), "catalog", Slips, PayResultsRead);
        Tag(app.MapPut("/api/hrm/my/payslip-password", async (PayslipPasswordRequest body, IPayslipService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetPasswordAsync(body, ct).ConfigureAwait(false))).OpenToLeavers(), "create", Slips, PayResultsRead);
        Tag(app.MapGet("/api/hrm/payroll-reports", async (IPayrollReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(ct).ConfigureAwait(false))), "catalog", Reports, PayslipPermissions.ReportsRead);
        Tag(app.MapGet("/api/hrm/payroll-reports/{code}", async (string code, [FromQuery] Guid runId, [FromQuery] int? limit, [FromQuery] int? offset, IPayrollReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code, runId, limit ?? 200, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Reports, PayslipPermissions.ReportsRead);
        Tag(app.MapGet("/api/hrm/pay/exceptions", async ([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? cursor, [FromQuery] int? limit, IPayExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReadAsync(from, to, cursor, limit ?? 50, ct).ConfigureAwait(false))), "catalog", Reports, PayslipPermissions.ReportsRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
