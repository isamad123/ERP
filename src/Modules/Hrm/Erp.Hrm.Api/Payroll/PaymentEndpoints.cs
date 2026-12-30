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
/// The payment endpoints of slice S1.40a (FR-HRM-PAY-23 to -25, GHR-02): make the payment batches of a finalized run, see a run's coverage, list and read batches, validate, download the bank
/// file, cancel before payment, load the bank's reply, confirm payments without one (G23), mark cheque and cash lines, the failed queue, pay failed lines again and reveal an account in full. Reads of the rows stay the generated
/// <c>/api/hrm/payment-batches</c> and <c>/payment-lines</c> (their generated writes are closed). Answers are as for the person endpoints.
/// </summary>
public static class PaymentEndpoints
{
    private const string Batches = "hrm.payment_batches";
    private const string Lines = "hrm.payment_lines";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapPost("/api/hrm/pay-runs/{id:guid}/payment-batches", async (Guid id, PaymentBatchesRequest body, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Batches, PaymentPermissions.BatchesCreate);
        Tag(app.MapGet("/api/hrm/pay-runs/{id:guid}/payment-coverage", async (Guid id, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CoverageAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Batches, PaymentPermissions.BatchesRead);
        Tag(app.MapGet("/api/hrm/payment-batch-views", async ([FromQuery] Guid? runId, [FromQuery] string? status, [FromQuery] int? limit, [FromQuery] int? offset, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(runId, status, limit ?? 50, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Batches, PaymentPermissions.BatchesRead);
        Tag(app.MapGet("/api/hrm/payment-batches/{id:guid}/detail", async (Guid id, [FromQuery] int? limit, [FromQuery] int? offset, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DetailAsync(id, limit ?? 100, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Batches, PaymentPermissions.BatchesRead);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/validate", async (Guid id, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ValidateAsync(id, ct).ConfigureAwait(false))), "record_action", Batches, PaymentPermissions.BatchesCreate);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/download", async (Guid id, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DownloadAsync(id, ct).ConfigureAwait(false))), "record_action", Batches, PaymentPermissions.BankFileDownload);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/cancel", async (Guid id, PaymentBatchCancelRequest body, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Batches, PaymentPermissions.BatchesCreate);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/status-import", async (Guid id, PaymentReplyRequest body, IPaymentStatusService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ImportReplyAsync(id, body, ct).ConfigureAwait(false))), "record_action", Batches, PaymentPermissions.StatusImport);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/confirm", async (Guid id, PaymentConfirmRequest body, IPaymentStatusService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ConfirmAsync(id, body, ct).ConfigureAwait(false))), "record_action", Batches, PaymentPermissions.StatusImport);
        Tag(app.MapPost("/api/hrm/payment-batches/{id:guid}/reissue", async (Guid id, PaymentReissueRequest body, IPaymentStatusService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReissueAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Batches, PaymentPermissions.Reissue);
        Tag(app.MapPost("/api/hrm/payment-lines/{id:guid}/mark", async (Guid id, PaymentLineMarkRequest body, IPaymentStatusService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MarkAsync(id, body, ct).ConfigureAwait(false))), "record_action", Lines, PaymentPermissions.StatusImport);
        Tag(app.MapGet("/api/hrm/payment-lines/{id:guid}/reveal", async (Guid id, IPaymentBatchService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RevealAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.BankAccountReveal), "record_action", Lines, PaymentPermissions.Reveal); // the account in full (review S1.61a M1)
        Tag(app.MapGet("/api/hrm/payment-failed-queue", async ([FromQuery] Guid? runId, [FromQuery] int? limit, [FromQuery] int? offset, IPaymentStatusService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.FailedQueueAsync(runId, limit ?? 100, offset ?? 0, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Lines, PaymentPermissions.LinesRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}
