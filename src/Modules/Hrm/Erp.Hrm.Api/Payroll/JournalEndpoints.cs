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
/// The payroll journal export (slice S1.45, FR-HRM-PAY-30, FR-XM-27; D-43 files for the customer's accounting package, no ledger): accounting events waiting for export, the preview
/// with the customer's account mappings, the export (a file with a checksum; the same events in the same format give the same file), the history, the reversal of an exported
/// event, and a run's journal with its export (which marks the run posted). The account mappings themselves are the generated <c>/api/itg/account-mappings</c>.
/// </summary>
public static class JournalEndpoints
{
    private const string Resource = "itg.journal_exports";
    private const string Runs = "hrm.pay_runs";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmJournalEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/journals/waiting", async ([FromQuery] Guid companyId, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WaitingAsync(companyId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Resource, JournalPermissions.Read);
        Tag(app.MapPost("/api/hrm/journals/preview", async (JournalEventsRequest body, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body.CompanyId, body.EventIds ?? [], ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Resource, JournalPermissions.Read);
        Tag(app.MapPost("/api/hrm/journals/exports", async (JournalExportRequest body, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExportAsync(body.CompanyId, body.EventIds ?? [], body.Format, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Resource, JournalPermissions.Export);
        Tag(app.MapGet("/api/hrm/journals/exports", async ([FromQuery] Guid companyId, [FromQuery] int? limit, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HistoryAsync(companyId, limit ?? 100, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Resource, JournalPermissions.Read);
        Tag(app.MapGet("/api/hrm/journals/exports/{id:guid}/file", async (Guid id, [FromQuery] Guid companyId, IPayJournalService s, CancellationToken ct) =>
        {
            var answer = await s.FileAsync(companyId, id, ct).ConfigureAwait(false);
            return answer.Refusal is not null ? PersonEndpoints.Answer(answer.Refusal) : Results.File(answer.File!.Content, answer.File.ContentType, answer.File.FileName);
        }).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Resource, JournalPermissions.Export);
        Tag(app.MapPost("/api/hrm/journals/events/{id:guid}/reverse", async (Guid id, [FromQuery] Guid companyId, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReverseAsync(companyId, id, ct).ConfigureAwait(false))), "record_action", Resource, JournalPermissions.Reverse);
        Tag(app.MapGet("/api/hrm/pay-runs/{id:guid}/journal", async (Guid id, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Runs, JournalPermissions.Read);
        Tag(app.MapPost("/api/hrm/pay-runs/{id:guid}/journal/export", async (Guid id, JournalFormatRequest body, IPayJournalService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExportRunAsync(id, body.Format, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Runs, JournalPermissions.Export);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}

/// <summary>Body of the preview: the company and the accounting events.</summary>
public sealed record JournalEventsRequest(Guid CompanyId, IReadOnlyList<Guid>? EventIds);

/// <summary>Body of an export: the company, the events and the file format (a code of the option list <c>itg.journal_formats</c>).</summary>
public sealed record JournalExportRequest(Guid CompanyId, IReadOnlyList<Guid>? EventIds, string? Format);

/// <summary>Body of a run's export.</summary>
public sealed record JournalFormatRequest(string? Format);
