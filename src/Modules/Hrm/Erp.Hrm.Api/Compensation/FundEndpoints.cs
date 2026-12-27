using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Compensation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Compensation;

/// <summary>
/// The provident fund, liability and total rewards endpoints of slice S1.44b (FR-HRM-CMP-04, CMP-06, CMP-07, GHR-06, FR-XM-32). The generated reads of the three fund tables stay; their generated writes are closed.
/// Every amount is salary-class data and every read that shows money is access-logged. A withdrawal, an adjustment or a profit allocation answers 202 and waits for a second person.
/// </summary>
public static class FundEndpoints
{
    private static readonly EntitlementMetadata Compensation = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmFundEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Provident fund (CMP-04).
        Tag(app.MapGet("/api/hrm/pf/accounts", async ([FromQuery] Guid companyId, [FromQuery] Guid? employmentId, [FromQuery] string? status, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AccountsAsync(companyId, employmentId, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.provident_fund_accounts", FundPermissions.AccountsRead);
        Tag(app.MapPost("/api/hrm/pf/accounts", async (FundAccountRequest body, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenAsync(body, ct).ConfigureAwait(false))), "create", "hrm.provident_fund_accounts", FundPermissions.AccountsCreate);
        Tag(app.MapPost("/api/hrm/pf/accounts/{id:guid}/close", async (Guid id, FundCloseRequest? body, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, body ?? new FundCloseRequest(), ct).ConfigureAwait(false))), "record_action", "hrm.provident_fund_accounts", FundPermissions.AccountsUpdate);
        Tag(app.MapGet("/api/hrm/pf/accounts/{id:guid}/statement", async (Guid id, [FromQuery] DateOnly? from, [FromQuery] DateOnly? until, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StatementAsync(id, from, until, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.provident_fund_accounts", FundPermissions.LedgerRead);
        Tag(app.MapGet("/api/hrm/pf/accounts/{id:guid}/statement/file", async (Guid id, [FromQuery] DateOnly? from, [FromQuery] DateOnly? until, [FromQuery] string? language, IFundService s, CancellationToken ct) =>
        {
            var result = await s.StatementFileAsync(id, from, until, language, ct).ConfigureAwait(false);
            return result.Body is RewardsFile file ? Results.File(file.Content, "application/pdf", file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.provident_fund_accounts", FundPermissions.LedgerRead);
        Tag(app.MapPost("/api/hrm/pf/accounts/{id:guid}/entries", async (Guid id, FundEntryRequest body, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestEntryAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.provident_fund_accounts", FundPermissions.LedgerCreate);
        Tag(app.MapPost("/api/hrm/pf/allocations", async (FundAllocationRequest body, IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AllocateAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", "hrm.provident_fund_ledger", FundPermissions.LedgerAllocate);
        Tag(app.MapGet("/api/hrm/my/provident-fund", async (IFundService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.provident_fund_accounts", FundPermissions.AccountsRead); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone

        // Liabilities (CMP-07).
        Tag(app.MapPost("/api/hrm/liabilities/accrue", async (LiabilityRunRequest body, ILiabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(body, ct).ConfigureAwait(false))), "create", "hrm.liability_accruals", FundPermissions.AccrualsCreate);
        Tag(app.MapGet("/api/hrm/liabilities", async ([FromQuery] Guid companyId, [FromQuery] Guid? payPeriodId, [FromQuery] string? kind, [FromQuery] Guid? employmentId, ILiabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, payPeriodId, kind, employmentId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.liability_accruals", FundPermissions.AccrualsRead);
        Tag(app.MapGet("/api/hrm/liabilities/summary", async ([FromQuery] Guid companyId, [FromQuery] Guid? payPeriodId, ILiabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(companyId, payPeriodId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.liability_accruals", FundPermissions.AccrualsRead);

        // Total rewards statements (CMP-06).
        Tag(app.MapGet("/api/hrm/rewards/{employmentId:guid}/{year:int}", async (Guid employmentId, int year, IRewardsService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StatementAsync(employmentId, year, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.employments", FundPermissions.RewardsRead);
        Tag(app.MapGet("/api/hrm/rewards/{employmentId:guid}/{year:int}/file", async (Guid employmentId, int year, [FromQuery] string? language, IRewardsService s, CancellationToken ct) =>
        {
            var result = await s.StatementFileAsync(employmentId, year, language, ct).ConfigureAwait(false);
            return result.Body is RewardsFile file ? Results.File(file.Content, "application/pdf", file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.employments", FundPermissions.RewardsRead);
        Tag(app.MapGet("/api/hrm/my/rewards", async (IRewardsService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.employments", FundPermissions.RewardsRead); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.compensation").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Compensation);
}
