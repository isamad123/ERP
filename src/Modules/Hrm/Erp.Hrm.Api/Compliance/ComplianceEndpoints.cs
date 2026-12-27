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
/// The compliance endpoints of slice S1.46a (FR-HRM-CPL-01, CPL-02, CPL-04) under <c>/api/hrm/compliance</c>: obligations, tasks (calendar and list, filing with a proof file, not applicable, giving a
/// task to a person), the summary behind the home tile, register and return templates and the generic registers. The generated reads of the three tables stay; the generated writes are closed.
/// Answers are as for the person endpoints.
/// </summary>
public static class ComplianceEndpoints
{
    private const string Obligations = "hrm.compliance_obligations";
    private const string Tasks = "hrm.compliance_tasks";
    private const string Templates = "hrm.statutory_return_templates";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmComplianceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string root = "/api/hrm/compliance";

        Tag(app.MapGet(root + "/obligations", async ([AsParameters] ListParameters q, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListObligationsAsync(q.IncludeInactive ?? false, ct).ConfigureAwait(false))), "catalog", Obligations, CompliancePermissions.ObligationsRead);
        Tag(app.MapGet(root + "/obligations/{id:guid}", async (Guid id, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetObligationAsync(id, ct).ConfigureAwait(false))), "record_action", Obligations, CompliancePermissions.ObligationsRead);
        Tag(app.MapPost(root + "/obligations", async (ObligationWrite body, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateObligationAsync(body, ct).ConfigureAwait(false))), "create", Obligations, CompliancePermissions.ObligationsCreate);
        Tag(app.MapPut(root + "/obligations/{id:guid}", async (Guid id, ObligationWrite body, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateObligationAsync(id, body, ct).ConfigureAwait(false))), "record_action", Obligations, CompliancePermissions.ObligationsUpdate);
        Tag(app.MapDelete(root + "/obligations/{id:guid}", async (Guid id, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireObligationAsync(id, ct).ConfigureAwait(false))), "record_action", Obligations, CompliancePermissions.ObligationsDelete);
        Tag(app.MapPost(root + "/obligations/{id:guid}/generate", async (Guid id, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(id, ct).ConfigureAwait(false))), "record_action", Obligations, CompliancePermissions.ObligationsUpdate);

        Tag(app.MapGet(root + "/tasks", async ([AsParameters] TaskParameters q, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TasksAsync(new ComplianceTaskQuery(q.CompanyId, q.Status, q.ObligationId, q.Mine ?? false, q.From, q.To, q.Page ?? 1, q.PageSize ?? 100), ct).ConfigureAwait(false))), "catalog", Tasks, CompliancePermissions.TasksRead);
        Tag(app.MapGet(root + "/summary", async ([AsParameters] SummaryParameters q, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(q.CompanyId, ct).ConfigureAwait(false))), "catalog", Tasks, CompliancePermissions.TasksRead);
        Tag(app.MapGet(root + "/risk", async ([AsParameters] RiskParameters q, IComplianceRiskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RiskAsync(q.CompanyId, q.Listed ?? 10, ct).ConfigureAwait(false))), "catalog", Tasks, CompliancePermissions.RiskRead);
        Tag(app.MapPost(root + "/tasks/{id:guid}/file", async (Guid id, TaskFileRequest body, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.FileAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tasks, CompliancePermissions.TasksUpdate);
        Tag(app.MapPost(root + "/tasks/{id:guid}/not-applicable", async (Guid id, TaskReasonRequest body, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NotApplicableAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tasks, CompliancePermissions.TasksUpdate);
        Tag(app.MapPost(root + "/tasks/{id:guid}/assign", async (Guid id, TaskAssignRequest body, IComplianceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignAsync(id, body, ct).ConfigureAwait(false))), "record_action", Tasks, CompliancePermissions.TasksUpdate);

        Tag(app.MapGet(root + "/templates", async ([AsParameters] TemplateParameters q, IReturnTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(q.Kind, q.IncludeInactive ?? false, ct).ConfigureAwait(false))), "catalog", Templates, CompliancePermissions.TemplatesRead);
        Tag(app.MapGet(root + "/template-objects", async (IReturnObjectCatalogue s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(ct).ConfigureAwait(false))), "catalog", Templates, CompliancePermissions.TemplatesRead);
        Tag(app.MapGet(root + "/templates/{id:guid}", async (Guid id, IReturnTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Templates, CompliancePermissions.TemplatesRead);
        Tag(app.MapPost(root + "/templates", async (ReturnTemplateWrite body, IReturnTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Templates, CompliancePermissions.TemplatesCreate);
        Tag(app.MapPut(root + "/templates/{id:guid}", async (Guid id, ReturnTemplateWrite body, IReturnTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Templates, CompliancePermissions.TemplatesUpdate);
        Tag(app.MapDelete(root + "/templates/{id:guid}", async (Guid id, IReturnTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAsync(id, ct).ConfigureAwait(false))), "record_action", Templates, CompliancePermissions.TemplatesDelete);

        Tag(app.MapGet(root + "/registers/catalogue", async ([AsParameters] SummaryParameters q, IRegisterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(q.CompanyId, ct).ConfigureAwait(false))), "catalog", Templates, CompliancePermissions.RegistersRun);
        Tag(app.MapGet(root + "/registers/{templateId:guid}/run", async (Guid templateId, [AsParameters] RunParameters q, IRegisterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(templateId, new RegisterQuery(null, q.From, q.To, q.PayRunId, q.Search), q.Limit, q.Offset, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Templates, CompliancePermissions.RegistersRun);
        app.MapHrmReturnEndpoints(); // S1.46b returns over locked runs and tax certificates
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);

    public sealed class RiskParameters
    {
        public Guid? CompanyId { get; init; }

        public int? Listed { get; init; }
    }

    public sealed class ListParameters
    {
        public bool? IncludeInactive { get; init; }
    }

    public sealed class TemplateParameters
    {
        public string? Kind { get; init; }

        public bool? IncludeInactive { get; init; }
    }

    public sealed class SummaryParameters
    {
        public Guid? CompanyId { get; init; }
    }

    /// <summary>The task list: <c>mine</c> is the tasks given to the caller (or their role); the dates filter the due date.</summary>
    public sealed class TaskParameters
    {
        public Guid? CompanyId { get; init; }

        public string? Status { get; init; }

        public Guid? ObligationId { get; init; }

        public bool? Mine { get; init; }

        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }

    /// <summary>A register run: a month range for the muster roll, a finalized pay run for the wage register.</summary>
    public sealed class RunParameters
    {
        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public Guid? PayRunId { get; init; }

        public string? Search { get; init; }

        public int? Limit { get; init; }

        public int? Offset { get; init; }
    }
}
