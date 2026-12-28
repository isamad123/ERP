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
/// The off-cycle endpoints of slice S1.39b (CR-112 S1.39b detail; Build items 6 to 10): salary holds and their release, the reversal of a result before payment, bonus
/// batches, the pending retroactive adjustments of a pay group with their deferral and cancellation, and the cancellation of an off-cycle run. Off-cycle runs themselves
/// are created by <c>POST /api/hrm/pay-runs</c> with a <c>kind</c> and go through the run endpoints of S1.35 and S1.38. Answers are as for the person endpoints; every
/// service checks its permission, the data scope and the salary class of amounts (GHR-06).
/// </summary>
public static class OffCycleEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmOffCycleEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Build item 8: holds (FR-HRM-PAY-09).
        Tag(app.MapPost("/api/hrm/pay-runs/{id:guid}/holds", async (Guid id, SalaryHoldRequest body, ISalaryHoldService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HoldAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.pay_runs", OffCyclePermissions.HoldManage);
        Tag(app.MapPost("/api/hrm/salary-holds/{id:guid}/release", async (Guid id, HoldReleaseRequest body, ISalaryHoldService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReleaseAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.salary_holds", OffCyclePermissions.HoldManage);
        Tag(app.MapGet("/api/hrm/salary-hold-views", async ([FromQuery] string? status, [FromQuery] Guid? payGroupId, ISalaryHoldService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(status, payGroupId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.salary_holds", "hrm.salary_holds.read");

        // Build item 9: reversal of one result before payment (FR-XM-27).
        Tag(app.MapPost("/api/hrm/pay-results/{id:guid}/reverse", async (Guid id, OffCycleReasonRequest body, IResultReversalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.pay_results", OffCyclePermissions.Reverse);
        Tag(app.MapGet("/api/hrm/pay-result-reversal-views", async ([FromQuery] Guid? runId, IResultReversalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(runId, ct).ConfigureAwait(false))), "catalog", "hrm.pay_result_reversals", PayRunPermissions.ResultsRead);

        // S1.82a (CR-201): the early salary releases of an early_salary run; the run itself is made by POST /api/hrm/pay-runs with its terms.
        Tag(app.MapGet("/api/hrm/pay-runs/{id:guid}/early-releases", async (Guid id, [FromQuery] int? limit, [FromQuery] int? offset, IEarlySalaryService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(id, limit, offset, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.pay_runs", PayRunPermissions.ResultsRead);

        // Build item 7: bonus batches (FR-HRM-PAY-08).
        Tag(app.MapPost("/api/hrm/bonus-batches/preview", async (BonusBatchInput body, IBonusBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", "hrm.pay_inputs", OffCyclePermissions.BonusManage);
        Tag(app.MapPost("/api/hrm/bonus-batches", async (BonusBatchInput body, IBonusBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", "hrm.pay_inputs", OffCyclePermissions.BonusManage);
        Tag(app.MapGet("/api/hrm/bonus-batches", async ([FromQuery] Guid? payPeriodId, IBonusBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(payPeriodId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.pay_inputs", OffCyclePermissions.BonusManage);

        // Build item 10 and CR-112 S1.39a detail m: pending adjustments per pay group, deferral from a run and cancellation (held for a second person).
        Tag(app.MapGet("/api/hrm/retro-adjustment-views", async ([FromQuery] Guid? payGroupId, [FromQuery] string? status, IRetroAdjustmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(payGroupId, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.retro_adjustments", "hrm.retro_adjustments.read");
        Tag(app.MapPost("/api/hrm/retro-adjustments/{id:guid}/defer", async (Guid id, RetroAdjustmentChange body, IRetroAdjustmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeferAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.retro_adjustments", OffCyclePermissions.RetroAdjust);
        Tag(app.MapPost("/api/hrm/retro-adjustments/{id:guid}/cancel", async (Guid id, RetroAdjustmentChange body, IRetroAdjustmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.retro_adjustments", OffCyclePermissions.RetroAdjust);

        // S1.62b (Build item 13): what an expense payment run or a held-salary release run of a pay group would pay; the runs are made by POST /api/hrm/pay-runs with their kind.
        Tag(app.MapGet("/api/hrm/expense-payments/waiting", async ([FromQuery] Guid payGroupId, [FromQuery] Guid payPeriodId, IPaymentRunQueries s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WaitingClaimsAsync(payGroupId, payPeriodId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.expense_claims", OffCyclePermissions.ExpensePaymentCreate);
        Tag(app.MapGet("/api/hrm/held-releases/waiting", async ([FromQuery] Guid payGroupId, [FromQuery] Guid? payPeriodId, IPaymentRunQueries s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WaitingHoldsAsync(payGroupId, payPeriodId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.salary_holds", OffCyclePermissions.HoldManage);

        // Build item 6: an off-cycle run made by mistake is cancelled before its review.
        Tag(app.MapPost("/api/hrm/pay-runs/{id:guid}/cancel", async (Guid id, OffCycleReasonRequest body, IOffCycleRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.pay_runs", PayRunPermissions.Run);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
