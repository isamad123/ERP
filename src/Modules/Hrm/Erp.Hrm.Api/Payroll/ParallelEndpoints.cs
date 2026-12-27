using System.Text.Json;
using System.Text.Json.Nodes;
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
/// The parallel-run endpoints of slice S1.62a (FR-HRM-PAY-35, FR-XM-32, GHR-06): comparisons of a locked pay run with the customer's legacy results, the import of the legacy file (multipart: the
/// file and the column mapping, <c>preview</c> to check without storing), the comparison, its differences, acceptance and assignment, the tolerance report, the sign-off request, and the customer's
/// mappings. The generated reads of the tables stay; their generated writes are closed. Amounts are salary-class data.
/// </summary>
public static class ParallelEndpoints
{
    private const long MaxUploadBytes = 20L * 1024 * 1024;
    private const long FormOverheadBytes = 1024L * 1024;
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmParallelEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/parallel-runs", async ([FromQuery] Guid companyId, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.parallel_runs", ParallelPermissions.Read);
        Tag(app.MapPost("/api/hrm/parallel-runs", async (ParallelRunRequest body, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapGet("/api/hrm/parallel-runs/{id:guid}", async (Guid id, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.parallel_runs", ParallelPermissions.Read);
        Tag(app.MapPut("/api/hrm/parallel-runs/{id:guid}/tolerance", async (Guid id, ParallelToleranceRequest body, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetToleranceAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapPost("/api/hrm/parallel-runs/{id:guid}/import", async (Guid id, HttpRequest request, IParallelRunService s, CancellationToken ct) =>
        {
            var read = await ReadImportAsync(request, ct).ConfigureAwait(false);
            return PersonEndpoints.Answer(await s.ImportAsync(id, read, ct).ConfigureAwait(false));
        }).DisableAntiforgery().WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxUploadBytes + FormOverheadBytes }), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapPost("/api/hrm/parallel-runs/{id:guid}/compare", async (Guid id, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompareAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapGet("/api/hrm/parallel-runs/{id:guid}/differences", async (Guid id, [AsParameters] DifferenceParameters q, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DifferencesAsync(id, new ParallelDifferenceFilter(q.Class, q.Accepted, q.EmploymentId, q.ComponentId, q.Unexplained, q.Offset, q.Limit), ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView),
            "record_action", "hrm.parallel_runs", ParallelPermissions.Read);
        Tag(app.MapPost("/api/hrm/parallel-runs/{id:guid}/accept", async (Guid id, ParallelAcceptRequest body, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcceptAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapPost("/api/hrm/parallel-runs/{id:guid}/assign", async (Guid id, ParallelAssignRequest body, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);
        Tag(app.MapGet("/api/hrm/parallel-runs/{id:guid}/report", async (Guid id, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.parallel_runs", ParallelPermissions.Read);
        Tag(app.MapPost("/api/hrm/parallel-runs/{id:guid}/signoff-request", async (Guid id, IParallelRunService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestSignoffAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.parallel_runs", ParallelPermissions.Manage);

        // The customer's mappings.
        Tag(app.MapGet("/api/hrm/parallel-mappings", async ([FromQuery] Guid companyId, [FromQuery] string? kind, IParallelMappingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, kind, ct).ConfigureAwait(false))), "catalog", "hrm.parallel_run_mappings", ParallelPermissions.Read);
        Tag(app.MapPost("/api/hrm/parallel-mappings", async (ParallelMappingRequest body, IParallelMappingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetAsync(body, ct).ConfigureAwait(false))), "create", "hrm.parallel_run_mappings", ParallelPermissions.Manage);
        Tag(app.MapPost("/api/hrm/parallel-mappings/{id:guid}/end", async (Guid id, MappingEnd body, IParallelMappingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndAsync(id, body?.ValidTo, ct).ConfigureAwait(false))), "record_action", "hrm.parallel_run_mappings", ParallelPermissions.Manage);
        Tag(app.MapPost("/api/hrm/parallel-mappings/import", async (HttpRequest request, IParallelMappingService s, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.Problem(statusCode: 400, title: "errors.hrm.parallel.file_empty");
            }

            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                return Results.Problem(statusCode: 413, title: "errors.hrm.parallel.file_too_large");
            }

            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0 || file.Length > MaxUploadBytes || !Guid.TryParse(form["companyId"], out var company))
            {
                return Results.Problem(statusCode: 400, title: "errors.hrm.parallel.file_empty");
            }

            await using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            return PersonEndpoints.Answer(await s.ImportAsync(company, buffer.ToArray(), file.FileName, string.Equals(form["preview"], "true", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false));
        }).DisableAntiforgery().WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxUploadBytes + FormOverheadBytes }), "create", "hrm.parallel_run_mappings", ParallelPermissions.Manage);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.parallel").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);

    /// <summary>Reads the multipart form: <c>file</c>, <c>mapping</c> (JSON: employeeKey, componentCode, amount, currency, delimiter, sheet) and <c>preview</c>. A request that is not a form reads as an empty import (the service answers 400).</summary>
    private static async Task<ParallelImportRequest> ReadImportAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
        {
            return new ParallelImportRequest([], string.Empty, null, false);
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return new ParallelImportRequest([], string.Empty, null, false);
        }

        var bytes = Array.Empty<byte>();
        var name = string.Empty;
        if (form.Files.GetFile("file") is { Length: > 0 } upload && upload.Length <= MaxUploadBytes)
        {
            await using var stream = upload.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            bytes = buffer.ToArray();
            name = upload.FileName;
        }
        else if (form.Files.GetFile("file") is { Length: > MaxUploadBytes })
        {
            bytes = new byte[MaxUploadBytes + 1]; // over the limit: the service refuses it with its own key
        }

        JsonObject? mapping = null;
        if (form.TryGetValue("mapping", out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                mapping = JsonNode.Parse(raw.ToString()) as JsonObject;
            }
            catch (JsonException)
            {
                mapping = null;
            }
        }

        return new ParallelImportRequest(bytes, name, mapping, string.Equals(form["preview"], "true", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record DifferenceParameters(string? Class, bool? Accepted, Guid? EmploymentId, Guid? ComponentId, bool? Unexplained, int? Offset, int? Limit);

    private sealed record MappingEnd(DateOnly? ValidTo);
}
