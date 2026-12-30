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
/// The final settlement endpoints of slice S1.43 (CR-099 S1.43 detail; FR-HRM-PAY-26, -27, FR-XM-29, FR-XM-32, FR-HRM-ONB-17): HR and payroll's settlement list and page, opening,
/// calculation, HR's lines and unreturned assets, the resolution of open items, sending for approval, cancelling and issuing the statement and letter; the employee's own
/// settlement and its acknowledgement. The settlement's run goes through the run endpoints of S1.35 and S1.38. Every service checks its permission, the data scope and the
/// salary class of amounts (GHR-06).
/// </summary>
public static class SettlementEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmSettlementEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string R = "hrm.final_settlements";

        Tag(app.MapGet("/api/hrm/settlements", async ([FromQuery] string? status, [FromQuery] Guid? employmentId, [FromQuery] string? search, [FromQuery] int? page, [FromQuery] int? pageSize,
            ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new SettlementQuery(status, employmentId, search, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", R, SettlementPermissions.Read);
        Tag(app.MapPost("/api/hrm/settlements", async (SettlementOpen body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenAsync(body, ct).ConfigureAwait(false))), "create", "hrm.separations", SettlementPermissions.Manage);
        Tag(app.MapGet("/api/hrm/settlements/{id:guid}", async (Guid id, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", R, SettlementPermissions.Read);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/calculate", async (Guid id, SettlementAction body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CalculateAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/lines", async (Guid id, SettlementLineInput body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddLineAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/lines/{lineId:guid}/remove", async (Guid id, Guid lineId, SettlementAction body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveLineAsync(id, lineId, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/assets", async (Guid id, SettlementAssetInput body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAssetAsync(id, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/items/{itemId:guid}/resolve", async (Guid id, Guid itemId, SettlementResolve body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResolveAsync(id, itemId, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/submit", async (Guid id, SettlementAction body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/cancel", async (Guid id, SettlementCancel body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/settlements/{id:guid}/documents", async (Guid id, SettlementAction body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IssueDocumentsAsync(id, body, ct).ConfigureAwait(false))), "record_action", R, SettlementPermissions.Manage);

        // Build item 6 (FR-HRM-ONB-17): the employee's own settlement and the acknowledgement of its documents (FR-HRM-PAY-27).
        Tag(app.MapGet("/api/hrm/me/settlement", async (ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "catalog", R, SettlementPermissions.Read); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        Tag(app.MapPost("/api/hrm/me/settlement/{id:guid}/acknowledge", async (Guid id, SettlementAction body, ISettlementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, body, ct).ConfigureAwait(false))).OpenToLeavers(), "record_action", R, SettlementPermissions.Acknowledge);
        // G24 (R-3861): the statement and the letter themselves, for the employee and for the limited sign-in of a leaver, whose page of letters is closed.
        Tag(app.MapGet("/api/hrm/me/settlement/{id:guid}/documents/{letterId:guid}", async (Guid id, Guid letterId, ISettlementService s, CancellationToken ct) =>
        {
            var result = await s.OwnDocumentAsync(id, letterId, ct).ConfigureAwait(false);
            return result.Body is PayslipFile file ? Results.File(file.Content, "application/pdf", file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "record_action", R, SettlementPermissions.Acknowledge);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
