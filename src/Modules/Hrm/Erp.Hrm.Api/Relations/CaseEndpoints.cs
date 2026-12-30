using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Relations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Relations;

/// <summary>
/// Employee-relations cases (slice S1.72a; FR-HRM-ERL-01 to -03, BR-14): case types, HR's intake and an employee's own grievance, the caller's invitations and
/// declaration, and the case itself (members, notes, stages, the decision proposal, withdrawal, closing, verification). Every endpoint checks its permission or
/// the caller's membership in its service; a case the caller may not read answers 404, so its existence is never revealed. A decision is made only through the
/// workflow (<c>/api/wf/tasks/{id}/approve|return|reject</c>, document type <c>hrm.case_decision</c>). Licence key <c>hrm.relations</c>.
/// </summary>
public static class CaseEndpoints
{
    private const string Types = "/api/hrm/case-types";
    private const string Cases = "/api/hrm/cases";
    private const string Mine = "/api/hrm/my/cases";

    private static readonly EntitlementMetadata Licence = new(CaseNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmCaseEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Case types (Build item 1)
        Tag(app.MapGet(Types, async ([FromQuery] Guid? companyId, [FromQuery] bool? includeRetired, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, includeRetired == true, ct).ConfigureAwait(false))), "catalog", "hrm.case_types", CasePermissions.TypesManage);
        Tag(app.MapPost(Types, async (CaseTypeWrite body, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.case_types", CasePermissions.TypesManage);
        Tag(app.MapGet(Types + "/raisable", async (ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RaisableAsync(ct).ConfigureAwait(false))), "catalog", "hrm.case_types", CasePermissions.Raise);
        Tag(app.MapGet(Types + "/openable", async ([FromQuery] Guid? companyId, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenableAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.cases", CasePermissions.Create); // S1.72e
        Tag(app.MapGet("/api/hrm/case-people", async ([FromQuery] Guid? companyId, [FromQuery] string? search, [FromQuery] bool? team, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PeopleAsync(companyId, search, team == true, ct).ConfigureAwait(false))), "catalog", "hrm.cases", CasePermissions.MemberAccess); // G1 (R-3268)
        Tag(app.MapGet(Types + "/{id:guid}", async (Guid id, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.case_types", CasePermissions.TypesManage);
        Tag(app.MapPost(Types + "/{id:guid}/versions", async (Guid id, CaseTypeWrite body, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.case_types", CasePermissions.TypesManage);
        Tag(app.MapPost(Types + "/{id:guid}/retire", async (Guid id, CaseTypeRetire body, ICaseTypeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.case_types", CasePermissions.TypesManage);

        // Opening a case: HR's intake and the employee's own grievance or complaint (Build item 1)
        Tag(app.MapPost(Cases, async (CaseOpen body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenAsync(body, ct).ConfigureAwait(false))), "create", "hrm.cases", CasePermissions.Create);
        Tag(app.MapPost(Mine, async (CaseRaise body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RaiseAsync(body, ct).ConfigureAwait(false))), "create", "hrm.cases", CasePermissions.Raise);
        Tag(app.MapGet(Mine, async (ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RaisedAsync(ct).ConfigureAwait(false))), "catalog", "hrm.cases", CasePermissions.Raise);
        Tag(app.MapGet(Mine + "/hr-people", async ([FromQuery] Guid? employmentId, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HrPeopleAsync(employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.Raise);

        // The invited member's view and declaration (Build item 1)
        Tag(app.MapGet("/api/hrm/my/case-invitations", async (ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.InvitationsAsync(ct).ConfigureAwait(false))), "catalog", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/declaration", async (Guid id, CaseDeclaration body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeclareAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);

        // The case (Build items 2 to 5)
        Tag(app.MapGet(Cases, async ([FromQuery] Guid? companyId, [FromQuery] string? status, [FromQuery] bool? asAuditor, [FromQuery] int? limit, [FromQuery] int? offset, [FromQuery] bool? asLineManager, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new CaseQuery(companyId, status, asAuditor, limit, offset, asLineManager), ct).ConfigureAwait(false))), "catalog", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/notes", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NotesAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/notes", async (Guid id, CaseNoteWrite body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddNoteAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/members", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MembersAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/members", async (Guid id, CaseMemberWrite body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddMemberAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/members/{memberId:guid}/remove", async (Guid id, Guid memberId, CaseReason body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveMemberAsync(id, memberId, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/stage-log", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StageLogAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/stage", async (Guid id, CaseStageMove body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveStageAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/decision", async (Guid id, CaseDecisionProposal body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposeDecisionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/withdraw", async (Guid id, CaseReason body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/close", async (Guid id, CaseReason body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/verify", async (Guid id, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.VerifyAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);

        // S1.72b (CR-166): disciplinary steps and documents, the appeal, proposed actions, legal hold, the anonymous reporter, exports (Build items 8 to 12)
        Tag(app.MapPost(Cases + "/{id:guid}/records", async (Guid id, CaseRecordWrite body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddRecordAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/notes/{noteId:guid}/documents", async (Guid id, Guid noteId, CaseDocumentWrite body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DocumentAsync(id, noteId, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/appeal", async (Guid id, CaseAppeal body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AppealAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/actions", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActionsAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/actions/{actionId:guid}/resolve", async (Guid id, Guid actionId, CaseActionResolve body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResolveActionAsync(id, actionId, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/legal-hold", async (Guid id, CaseLegalHold body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LegalHoldAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/reporter-messages", async (Guid id, CaseReporterMessage body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReporterMessageAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/exports", async (Guid id, CaseExportRequest body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestExportAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapGet(Cases + "/{id:guid}/exports", async (Guid id, [FromQuery] string? purpose, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExportsAsync(id, purpose, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        Tag(app.MapPost(Cases + "/{id:guid}/exports/{exportId:guid}/decide", async (Guid id, Guid exportId, CaseExportDecision body, ICaseService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideExportAsync(id, exportId, body, ct).ConfigureAwait(false))), "record_action", "hrm.cases", CasePermissions.MemberAccess);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}
