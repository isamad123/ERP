using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Checklists;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Checklists;

/// <summary>
/// The checklist endpoints of slice S1.25a (FR-HRM-ONB-01, ONB-04): templates under <c>/api/hrm/checklist-setup/templates</c>, the HR overview <c>/api/hrm/onboarding/checklists</c>, an employment's
/// checklists and starting one (<c>/api/hrm/employments/{id}/checklists</c>), cancelling (<c>/api/hrm/checklists/{id}/cancel</c>) and the task list with its actions (<c>/api/hrm/checklist-tasks</c>).
/// The generated reads of templates and checklists stay; the generated writes are closed. Answers are as for the person endpoints.
/// </summary>
public static class ChecklistEndpoints
{
    private const string Templates = "hrm.checklist_templates";
    private const string Checklists = "hrm.checklists";
    private const string Items = "hrm.checklist_items";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmChecklistEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/checklist-setup/templates", async ([AsParameters] TemplateParameters q, IChecklistTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(q.Kind, q.IncludeInactive ?? false, ct).ConfigureAwait(false))), "catalog", Templates, ChecklistPermissions.TemplatesRead);
        Tag(app.MapGet("/api/hrm/checklist-setup/templates/{id:guid}", async (Guid id, IChecklistTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Templates, ChecklistPermissions.TemplatesRead);
        Tag(app.MapPost("/api/hrm/checklist-setup/templates", async (TemplateWrite body, IChecklistTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Templates, ChecklistPermissions.TemplatesCreate);
        Tag(app.MapPut("/api/hrm/checklist-setup/templates/{id:guid}", async (Guid id, TemplateWrite body, IChecklistTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Templates, ChecklistPermissions.TemplatesUpdate);
        Tag(app.MapDelete("/api/hrm/checklist-setup/templates/{id:guid}", async (Guid id, IChecklistTemplateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAsync(id, ct).ConfigureAwait(false))), "record_action", Templates, ChecklistPermissions.TemplatesDelete);

        Tag(app.MapGet("/api/hrm/onboarding/checklists", async ([AsParameters] OverviewParameters q, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OverviewAsync(new ChecklistQuery(q.Kind, q.Status, q.EmploymentId, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))), "catalog", Checklists, ChecklistPermissions.ChecklistsRead);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/checklists", async (Guid id, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OfEmploymentAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.employments", ChecklistPermissions.ChecklistsRead);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/checklists", async (Guid id, ChecklistStart body, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StartAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.employments", ChecklistPermissions.ChecklistsCreate);
        Tag(app.MapPost("/api/hrm/checklists/{id:guid}/cancel", async (Guid id, TaskDecision body, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", Checklists, ChecklistPermissions.ChecklistsUpdate);

        Tag(app.MapGet("/api/hrm/checklist-tasks", async ([AsParameters] TaskParameters q, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TasksAsync(new TaskQuery(q.Mine ?? true, q.Status, q.ChecklistId, q.EmploymentId, q.Overdue, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))), "catalog", Items, ChecklistPermissions.ItemsRead);
        Tag(app.MapPost("/api/hrm/checklist-tasks/{id:guid}/claim", async (Guid id, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClaimAsync(id, ct).ConfigureAwait(false))), "record_action", Items, ChecklistPermissions.ItemsUpdate);
        Tag(app.MapPost("/api/hrm/checklist-tasks/{id:guid}/done", async (Guid id, TaskDecision body, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DoneAsync(id, body, ct).ConfigureAwait(false))), "record_action", Items, ChecklistPermissions.ItemsUpdate);
        Tag(app.MapPost("/api/hrm/checklist-tasks/{id:guid}/not-applicable", async (Guid id, TaskDecision body, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NotApplicableAsync(id, body, ct).ConfigureAwait(false))), "record_action", Items, ChecklistPermissions.ItemsUpdate);
        Tag(app.MapPost("/api/hrm/checklist-tasks/{id:guid}/waive", async (Guid id, TaskDecision body, IChecklistService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WaiveAsync(id, body, ct).ConfigureAwait(false))), "record_action", Items, ChecklistPermissions.ItemsWaive);

        // S1.73b (FR-HRM-ONB-02, ONB-10): the buddy of a new hire, the buddy's own list, the pre-boarding page and starting the form of an item.
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/buddies", async (Guid id, IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BuddiesOfAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.employments", OnboardingPermissions.BuddiesRead);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/buddies", async (Guid id, BuddyAssign body, IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignBuddyAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.employments", OnboardingPermissions.BuddiesManage);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/buddies/end", async (Guid id, BuddyEnd body, IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndBuddyAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.employments", OnboardingPermissions.BuddiesManage);
        Tag(app.MapGet("/api/hrm/my/buddy-of", async (IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyBuddiesAsync(ct).ConfigureAwait(false))), "catalog", "hrm.onboarding_buddies", OnboardingPermissions.BuddiesReadOwn);
        Tag(app.MapGet("/api/hrm/me/preboarding", async (IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyPreboardingAsync(ct).ConfigureAwait(false))), "catalog", Items, ChecklistPermissions.ItemsRead);
        Tag(app.MapPost("/api/hrm/checklist-tasks/{id:guid}/start-form", async (Guid id, IOnboardingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StartFormAsync(id, ct).ConfigureAwait(false))), "record_action", Items, ChecklistPermissions.ItemsUpdate);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);

    /// <summary>The query of the template list.</summary>
    public sealed class TemplateParameters
    {
        public string? Kind { get; init; }

        public bool? IncludeInactive { get; init; }
    }

    /// <summary>The query of the checklist overview.</summary>
    public sealed class OverviewParameters
    {
        public string? Kind { get; init; }

        public string? Status { get; init; }

        public Guid? EmploymentId { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }

    /// <summary>The query of the task list: <c>mine</c> (the default) is the caller's own tasks, otherwise the tasks of the checklists HR may see.</summary>
    public sealed class TaskParameters
    {
        public bool? Mine { get; init; }

        public string? Status { get; init; }

        public Guid? ChecklistId { get; init; }

        public Guid? EmploymentId { get; init; }

        public bool? Overdue { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }
}
