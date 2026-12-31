using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Compliance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Compliance;

/// <summary>
/// The endpoints of returns and tax certificates (slice S1.46b; FR-HRM-CPL-02, CPL-05): <c>/api/hrm/compliance/returns</c> (make a return over locked pay runs, list, one, its file) and
/// <c>/api/hrm/tax-certificates</c> (ask for a tax year's certificates, list, one, its file) with the employee's own <c>/api/hrm/my/tax-certificates</c>. Answers are as for the person endpoints.
/// </summary>
public static class ReturnEndpoints
{
    private const string Returns = "hrm.statutory_returns";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmReturnEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string root = "/api/hrm/compliance/returns";
        Tag(app.MapGet(root, async ([AsParameters] ReturnListParameters q, IReturnService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new ReturnListQuery(q.CompanyId, q.ReturnCode, q.PeriodLabel, q.IncludeSuperseded ?? false, q.Limit ?? 100, q.Offset ?? 0), ct).ConfigureAwait(false))), "catalog", ReturnPermissions.Read);
        Tag(app.MapPost(root + "/generate", async (ReturnGenerateRequest body, IReturnService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(body, ct).ConfigureAwait(false))), "record_action", ReturnPermissions.Generate);
        Tag(app.MapGet(root + "/{id:guid}", async (Guid id, IReturnService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", ReturnPermissions.Read);
        Tag(app.MapGet(root + "/{id:guid}/file", async (Guid id, IReturnService s, CancellationToken ct) =>
        {
            var result = await s.FileAsync(id, ct).ConfigureAwait(false);
            return result.Body is ReturnFile file ? Results.File(file.Content, file.ContentType, file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView), "record_action", ReturnPermissions.Read);

        const string certificates = "/api/hrm/tax-certificates";
        Tag(app.MapGet(certificates, async ([AsParameters] CertificateListParameters q, ITaxCertificateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new CertificateListQuery(q.CompanyId, q.TaxYear, q.EmploymentId, q.IncludeSuperseded ?? false, q.Limit ?? 100, q.Offset ?? 0), ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", ReturnPermissions.CertificateReadAll);
        Tag(app.MapPost(certificates + "/generate", async (CertificateGenerateRequest body, ITaxCertificateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(body, ct).ConfigureAwait(false))), "record_action", ReturnPermissions.CertificateGenerate);
        Tag(app.MapGet(certificates + "/{id:guid}", async (Guid id, ITaxCertificateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "record_action", ReturnPermissions.OwnRead); // S1.68d (R-1214)
        Tag(app.MapGet(certificates + "/{id:guid}/file", async (Guid id, ITaxCertificateService s, CancellationToken ct) =>
        {
            var result = await s.FileAsync(id, ct).ConfigureAwait(false);
            return result.Body is ReturnFile file ? Results.File(file.Content, file.ContentType, file.FileName) : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "record_action", ReturnPermissions.OwnRead); // S1.68d (R-1214): a tax certificate is pay data, behind the payslip gate on a phone
        Tag(app.MapGet("/api/hrm/my/tax-certificates", async (ITaxCertificateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView).OpenToLeavers(), "catalog", ReturnPermissions.OwnRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) =>
        endpoint.WithTags(Returns).WithMetadata(new HrmEndpointMetadata(kind, Returns, permission), Payroll);

    public sealed class ReturnListParameters
    {
        public Guid? CompanyId { get; init; }

        public string? ReturnCode { get; init; }

        public string? PeriodLabel { get; init; }

        public bool? IncludeSuperseded { get; init; }

        public int? Limit { get; init; }

        public int? Offset { get; init; }
    }

    public sealed class CertificateListParameters
    {
        public Guid? CompanyId { get; init; }

        public int? TaxYear { get; init; }

        public Guid? EmploymentId { get; init; }

        public bool? IncludeSuperseded { get; init; }

        public int? Limit { get; init; }

        public int? Offset { get; init; }
    }
}
