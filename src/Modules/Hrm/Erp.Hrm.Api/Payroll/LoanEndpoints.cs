using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Choices;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Payroll;

/// <summary>
/// The loan endpoints of slice S1.41 (FR-HRM-LON-01 to -03, -05, -07, GHR-06): create, change and switch off loan types; preview and apply for a loan (the application goes to the
/// approval route <c>hrm.loan_application</c>, so the answer is 202); a loan's detail with its schedule, ledger and balance; cancel an approved loan; record the payout; hold a repayment
/// received outside payroll for a second person (<c>/api/iam/maker-checker-requests</c> decides it); and the outstanding and reconciliation reports. Reads of the rows stay the generated
/// <c>/api/hrm/loan-types</c>, <c>/loans</c>, <c>/loan-installments</c> and <c>/loan-transactions</c> (their generated writes are closed). Answers are as for the person endpoints.
/// </summary>
public static class LoanEndpoints
{
    private const string Types = "hrm.loan_types";
    private const string Loans = "hrm.loans";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmLoanEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Gap part G2 (R-2944): the pay parts and loan policies a type is made from, as names only, for whoever may make or change a type.
        Tag(app.MapGet("/api/hrm/loan-types/choices", async (Guid companyId, IFormChoiceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LoanTypeAsync(companyId, ct).ConfigureAwait(false))), "catalog", Types, LoanPermissions.TypesCreate);

        Tag(app.MapPost("/api/hrm/loan-types", async (LoanTypeRequest body, ILoanTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Types, LoanPermissions.TypesCreate);
        Tag(app.MapPut("/api/hrm/loan-types/{id:guid}", async (Guid id, LoanTypeRequest body, ILoanTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Types, LoanPermissions.TypesUpdate);

        // S1.76b (R-2318): the largest amount of a loan is a multiple of the salary; the preview answers it and a refused application names it.
        Tag(app.MapPost("/api/hrm/loans/preview", async (LoanApplicationRequest body, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", Loans, LoanPermissions.Apply);
        Tag(app.MapPost("/api/hrm/loans", async (LoanApplicationRequest body, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplyAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", Loans, LoanPermissions.Apply);
        // Part G29 (R-3939): who the loans of a page belong to, and the kind of each.
        Tag(app.MapGet("/api/hrm/loans/people", async (Guid[] ids, Erp.Hrm.Application.People.IRecordPeople s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OfLoansAsync(ids, ct).ConfigureAwait(false))), "catalog", Loans, LoanPermissions.LoansRead);
        Tag(app.MapGet("/api/hrm/loans/{id:guid}/detail", async (Guid id, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DetailAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Loans, LoanPermissions.LoansRead); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        Tag(app.MapPost("/api/hrm/loans/{id:guid}/cancel", async (Guid id, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, ct).ConfigureAwait(false))), "record_action", Loans, LoanPermissions.Cancel);
        Tag(app.MapPost("/api/hrm/loans/{id:guid}/disburse", async (Guid id, LoanDisbursementRequest body, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DisburseAsync(id, body, ct).ConfigureAwait(false))), "record_action", Loans, LoanPermissions.Disburse);
        Tag(app.MapPost("/api/hrm/loans/{id:guid}/receipts", async (Guid id, LoanReceiptRequest body, ILoanService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReceiptAsync(id, body, ct).ConfigureAwait(false))), "record_action", Loans, LoanPermissions.Receipt);

        Tag(app.MapPost("/api/hrm/loan-change-requests", async (LoanChangeRequestBody body, ILoanChangeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestAsync(body, ct).ConfigureAwait(false))), "create", Loans, LoanPermissions.ChangeRequest); // S1.75c
        Tag(app.MapPost("/api/hrm/loans/{id:guid}/installments/{installmentId:guid}/adjust", async (Guid id, Guid installmentId, LoanInstallmentAdjustBody body, ILoanChangeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AdjustAsync(id, installmentId, body, ct).ConfigureAwait(false))), "record_action", Loans, LoanPermissions.InstallmentsAdjust); // S1.75c

        Tag(app.MapGet("/api/hrm/employments/{id:guid}/loan-transfer", async (Guid id, ILoanTransferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Loans, LoanPermissions.LoansRead); // S1.75b, FR-XM-30
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/loan-transfer", async (Guid id, LoanTransferInput body, ILoanTransferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Loans, LoanPermissions.Transfer);

        Tag(app.MapGet("/api/hrm/loan-reports/outstanding", async ([FromQuery] Guid? companyId, [FromQuery] bool? stayedBehind, [FromQuery] int? limit, [FromQuery] int? offset, ILoanReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OutstandingAsync(companyId, stayedBehind ?? false, limit ?? 100, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Loans, LoanPermissions.ReportsRead);
        Tag(app.MapGet("/api/hrm/loan-reports/reconciliation", async ([FromQuery] Guid? companyId, ILoanReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReconciliationAsync(companyId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Loans, LoanPermissions.ReportsRead);
        Tag(app.MapGet("/api/hrm/loan-reports/benefit-facts", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, ILoanReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BenefitFactsAsync(companyId, from, to, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Loans, LoanPermissions.ReportsRead); // S1.75d, FR-HRM-LON-06
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
