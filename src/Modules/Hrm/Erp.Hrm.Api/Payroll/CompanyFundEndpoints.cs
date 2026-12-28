using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Payroll;

/// <summary>
/// The endpoints of slice S1.54d (CR-126 S1.54d detail b to d): company-level funds (<c>/api/hrm/company-funds</c>: years, the base, approval, recalculation, sending back, lock,
/// reversal, cancel, workers and the payable report), tax elections (<c>/api/hrm/tax-elections</c>, <c>/api/hrm/employments/{id}/tax-elections</c>) and the taxpayer class
/// (<c>/api/hrm/pay/tax/classes</c>). Answers are as for the person endpoints; every endpoint checks its permission, the company's grant and the data scope in its service.
/// </summary>
public static class CompanyFundEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmCompanyFundEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string Funds = "hrm.company_contributions";
        Tag(app.MapGet("/api/hrm/company-funds", async (Guid? companyId, string? status, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Funds, CompanyFundPermissions.Read);
        Tag(app.MapGet("/api/hrm/company-funds/payable", async (Guid? companyId, DateOnly? endFrom, DateOnly? endTo, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PayableAsync(companyId, endFrom, endTo, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Funds, CompanyFundPermissions.Read);
        Tag(app.MapGet("/api/hrm/company-funds/{id:guid}", async (Guid id, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Read);
        Tag(app.MapGet("/api/hrm/company-funds/{id:guid}/workers", async (Guid id, bool? eligibleOnly, int? page, int? pageSize, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WorkersAsync(id, eligibleOnly ?? false, page ?? 1, pageSize ?? 50, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.WorkersRead);
        Tag(app.MapPost("/api/hrm/company-funds", async (CompanyFundInput body, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", Funds, CompanyFundPermissions.Manage);
        Tag(app.MapPut("/api/hrm/company-funds/{id:guid}", async (Guid id, CompanyFundInput body, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Manage);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/approve", async (Guid id, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApproveAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Approve);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/recalculate", async (Guid id, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecalculateAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Approve);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/return", async (Guid id, CompanyFundReason body, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReturnAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Manage);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/lock", async (Guid id, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LockAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Approve);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/reverse", async (Guid id, CompanyFundReason body, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReverseAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Approve);
        Tag(app.MapPost("/api/hrm/company-funds/{id:guid}/cancel", async (Guid id, CompanyFundReason body, ICompanyFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Funds, CompanyFundPermissions.Manage);

        const string Elections = "hrm.tax_elections";
        Tag(app.MapGet("/api/hrm/tax-election-queue", async (Guid? companyId, int? taxYear, string? status, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, taxYear, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Elections, TaxElectionPermissions.Read);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/tax-elections", async (Guid id, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ForEmploymentAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Elections, TaxElectionPermissions.Read);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/tax-elections", async (Guid id, TaxElectionInput body, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecordAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Elections, TaxElectionPermissions.Record);
        Tag(app.MapPost("/api/hrm/tax-elections/{id:guid}/decide", async (Guid id, TaxElectionDecision body, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Elections, TaxPermissions.Verify);
        Tag(app.MapPost("/api/hrm/tax-elections/{id:guid}/withdraw", async (Guid id, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Elections, TaxElectionPermissions.Record);

        const string Classes = "hrm.taxpayer_class_records";
        Tag(app.MapGet("/api/hrm/pay/tax/classes", async (Guid? companyId, int? taxYear, Guid? employmentId, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClassesAsync(companyId, taxYear, employmentId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Classes, TaxElectionPermissions.ClassRead);
        Tag(app.MapPost("/api/hrm/pay/tax/classes/evaluate", async (TaxClassEvaluateInput body, ITaxElectionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EvaluateClassesAsync(body, ct).ConfigureAwait(false))), "create", Classes, TaxElectionPermissions.ClassEvaluate);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
