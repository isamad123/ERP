using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Choices;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Payroll;

/// <summary>
/// The income tax endpoints of slice S1.36b (CR-109 S1.36b detail): the employee's own declarations (<c>/api/hrm/me/tax-declarations</c>), the verifier's queue and line
/// decisions (<c>/api/hrm/tax-declaration-queue</c>, <c>/tax-declaration-views/{id}</c>, <c>/tax-declarations/{id}/lines/{lineId}/decide</c>), previous-employer income of an employment, the read-only preview of new table or rule versions
/// (<c>POST /api/hrm/pay/tax/preview</c>), the plain-language figures of a result's income tax and the statutory table versions. Answers are as for the person endpoints;
/// every endpoint checks its permission and data scope in its service.
/// </summary>
public static class TaxEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmTaxEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string Declarations = "hrm.tax_declarations";
        Tag(app.MapGet("/api/hrm/me/tax-declarations", async (Guid? employmentId, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(employmentId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Declarations, TaxPermissions.Declare); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        Tag(app.MapPut("/api/hrm/me/tax-declarations/{taxYear:int}", async (int taxYear, TaxDeclarationInput body, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(taxYear, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", Declarations, TaxPermissions.Declare);
        Tag(app.MapPost("/api/hrm/me/tax-declarations/{taxYear:int}/submit", async (int taxYear, Guid? employmentId, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(taxYear, employmentId, ct).ConfigureAwait(false))), "create", Declarations, TaxPermissions.Declare);
        Tag(app.MapGet("/api/hrm/tax-declaration-queue", async (string? status, int? taxYear, int? page, int? pageSize, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.QueueAsync(status, taxYear, page ?? 1, pageSize ?? 50, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Declarations, TaxPermissions.DeclarationsRead);
        Tag(app.MapGet("/api/hrm/tax-declaration-views/{id:guid}", async (Guid id, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Declarations, TaxPermissions.DeclarationsRead);
        Tag(app.MapPost("/api/hrm/tax-declarations/{id:guid}/lines/{lineId:guid}/decide", async (Guid id, Guid lineId, TaxLineDecision body, ITaxDeclarationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideLineAsync(id, lineId, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Declarations, TaxPermissions.Verify);

        const string Previous = "hrm.previous_employer_income";
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/previous-employer-income", async (Guid id, IPreviousEmployerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Previous, TaxPermissions.PreviousRead);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/previous-employer-income", async (Guid id, PreviousEmployerInput body, IPreviousEmployerService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))), "record_action", Previous, TaxPermissions.PreviousCreate);

        Tag(app.MapPost("/api/hrm/pay/tax/preview", async (TaxPreviewInput body, ITaxPreviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.pay_runs", TaxPermissions.Preview);
        Tag(app.MapGet("/api/hrm/pay-results/{id:guid}/tax-explanation", async (Guid id, ITaxPreviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExplainAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.pay_results", PayRunPermissions.TraceRead); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        Tag(app.MapGet("/api/hrm/pay/tax/rules", async (IFormChoiceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TaxRuleVersionsAsync(ct).ConfigureAwait(false))), "catalog", "hrm.pay_runs", TaxPermissions.Preview);
        Tag(app.MapGet("/api/hrm/pay/tax/tables", async (string? code, ITaxPreviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TablesAsync(code, ct).ConfigureAwait(false))), "catalog", "hrm.statutory_tables", TaxPermissions.TablesRead);
        Tag(app.MapPost("/api/hrm/pay/tax/tables", async (TaxTableInput body, ITaxPreviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddTableAsync(body, ct).ConfigureAwait(false))), "create", "hrm.statutory_tables", TaxPermissions.TablesCreate);
        Tag(app.MapPost("/api/hrm/pay/tax/tables/{id:guid}/correct", async (Guid id, TaxTableCorrectionInput body, ITaxPreviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CorrectTableAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.statutory_tables", TaxPermissions.TablesCreate);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
