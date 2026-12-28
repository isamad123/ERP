using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Documents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Documents;

/// <summary>
/// The employee document vault endpoints of slice S1.24a (FR-HRM-DOC-01 to DOC-03, GHR-02): the entries the caller may see (<c>/api/hrm/documents</c>, with <c>mine</c> for the employee's
/// own page), filing a paper, handing in its file, HR's verify and reject, removing, requests for papers to one employee or a selection (<c>/api/hrm/document-requests</c>) and the document types
/// (<c>/api/hrm/document-types</c>). Files are attached through the kernel file API under the owner type <c>hrm.employee_documents</c>. The generated reads of the table
/// (<c>/api/hrm/employee-documents</c>) stay; its generated writes are closed. Answers are as for the person endpoints.
/// </summary>
public static class DocumentEndpoints
{
    private const string Resource = "hrm.employee_documents";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/documents", async ([AsParameters] ListParameters q, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new VaultQuery(q.EmploymentId, q.Status, q.DocumentType, q.Overdue, q.ExpiringSoon, q.Mine ?? false, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", VaultPermissions.Read);
        Tag(app.MapGet("/api/hrm/documents/{id:guid}", async (Guid id, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", VaultPermissions.Read);
        Tag(app.MapPost("/api/hrm/documents", async (VaultCreate body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", VaultPermissions.Create);
        Tag(app.MapPost("/api/hrm/documents/{id:guid}/submit", async (Guid id, VaultSubmit body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", VaultPermissions.Update);
        Tag(app.MapPost("/api/hrm/documents/{id:guid}/verify", async (Guid id, VaultVerify body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.VerifyAsync(id, body, ct).ConfigureAwait(false))), "record_action", VaultPermissions.Verify);
        Tag(app.MapPost("/api/hrm/documents/{id:guid}/reject", async (Guid id, VaultReject body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RejectAsync(id, body, ct).ConfigureAwait(false))), "record_action", VaultPermissions.Verify);
        Tag(app.MapDelete("/api/hrm/documents/{id:guid}", async (Guid id, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveAsync(id, ct).ConfigureAwait(false))), "record_action", VaultPermissions.Remove);
        Tag(app.MapPost("/api/hrm/document-requests", async (DocumentRequestInput body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestAsync(body, ct).ConfigureAwait(false))), "create", VaultPermissions.Request);
        Tag(app.MapGet("/api/hrm/document-types", async (IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TypesAsync(ct).ConfigureAwait(false))), "catalog", VaultPermissions.Read);
        Wide(app.MapPost("/api/hrm/document-types", async (DocumentTypeWrite body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveTypeAsync(null, body, ct).ConfigureAwait(false))), "create", VaultPermissions.ManageTypes);
        Wide(app.MapPut("/api/hrm/document-types/{code}", async (string code, DocumentTypeWrite body, IDocumentVaultService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveTypeAsync(code, body, ct).ConfigureAwait(false))), "record_action", VaultPermissions.ManageTypes);
        return app;
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) =>
        endpoint.WithTags(Resource).WithMetadata(new HrmEndpointMetadata(kind, Resource, permission), Core);

    /// <summary>The query of the vault list.</summary>
    public sealed class ListParameters
    {
        public Guid? EmploymentId { get; init; }

        public string? Status { get; init; }

        public string? DocumentType { get; init; }

        public bool? Overdue { get; init; }

        public bool? ExpiringSoon { get; init; }

        public bool? Mine { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }
}
