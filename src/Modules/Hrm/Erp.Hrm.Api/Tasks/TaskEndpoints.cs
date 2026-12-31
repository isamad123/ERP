using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Tasks;
using Erp.Kernel.Contracts.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Tasks;

/// <summary>
/// Field tasks (slice S1.67a; FR-HRM-TFA-01 to -70 as built in part a, ATT-39): task types and templates with their package, tasks (drafts, assignment, reassignment,
/// every status change, the assignee's work, comments, history, submissions), the caller's own tasks and field-duty assignments. Every endpoint checks its permission and
/// scope in its service; answers are as for the person endpoints. The assignee's actions are mobile commands (<c>Access/mobile-commands.json</c>): sent from the phone
/// with <c>Idempotency-Key</c> they answer a receipt and may be queued offline, except hold and resume, which need the server (finding 10). A review decision is made
/// only through the workflow (<c>/api/wf/tasks/{id}/approve|return|reject</c>).
/// </summary>
public static class TaskEndpoints
{
    private const string Types = "/api/hrm/task-types";
    private const string Templates = "/api/hrm/task-templates";
    private const string Tasks = "/api/hrm/tasks";
    private const string Duty = "/api/hrm/field-duty-assignments";

    private static readonly EntitlementMetadata Licence = new(TaskNames.Entitlement, "hrm");
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmTaskEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Types and templates (Build item 1)
        Tag(app.MapGet(Types, async ([FromQuery] Guid? companyId, [FromQuery] bool? includeRetired, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TypesAsync(companyId, includeRetired == true, ct).ConfigureAwait(false))), "catalog", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapPost(Types, async (TaskTypeWrite body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateTypeAsync(body, ct).ConfigureAwait(false))), "create", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapGet(Types + "/{id:guid}", async (Guid id, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TypeAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapPost(Types + "/{id:guid}/versions", async (Guid id, TaskTypeWrite body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewTypeVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapPost(Types + "/{id:guid}/retire", async (Guid id, TaskSetupRetire body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireTypeAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapGet(Templates, async ([FromQuery] Guid? companyId, [FromQuery] bool? includeRetired, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TemplatesAsync(companyId, includeRetired == true, ct).ConfigureAwait(false))), "catalog", "hrm.task_templates", TaskPermissions.TemplatesManage);
        Tag(app.MapPost(Templates, async (TaskTemplateWrite body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateTemplateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.task_templates", TaskPermissions.TemplatesManage);
        Tag(app.MapGet(Templates + "/{id:guid}", async (Guid id, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TemplateAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.task_templates", TaskPermissions.TemplatesManage);
        Tag(app.MapPost(Templates + "/{id:guid}/versions", async (Guid id, TaskTemplateWrite body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewTemplateVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.task_templates", TaskPermissions.TemplatesManage);
        Tag(app.MapPost(Templates + "/{id:guid}/retire", async (Guid id, TaskSetupRetire body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireTemplateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.task_templates", TaskPermissions.TemplatesManage);
        Tag(app.MapGet("/api/hrm/task-setup/export", async ([FromQuery] Guid? companyId, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExportAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.task_types", TaskPermissions.TypesManage);
        Tag(app.MapPost("/api/hrm/task-setup/import", async (TaskSetupImport body, ITaskSetupService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ImportAsync(body, ct).ConfigureAwait(false))), "create", "hrm.task_types", TaskPermissions.TypesManage);

        // Tasks: drafts, assignment and the reads (Build items 2, 3)
        Tag(app.MapGet(Tasks, async ([AsParameters] TaskListQuery q, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(q.ToQuery(), ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Read);
        Tag(app.MapGet("/api/hrm/my/tasks", async ([AsParameters] TaskListQuery q, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(q.ToQuery(), ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Update);
        Tag(app.MapPost(Tasks, async (TaskWrite body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.tasks", TaskPermissions.Create);
        Tag(app.MapGet(Tasks + "/{id:guid}", async (Guid id, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Read);
        Tag(app.MapPut(Tasks + "/{id:guid}", async (Guid id, TaskWrite body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateDraftAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Create);
        Tag(app.MapGet(Tasks + "/{id:guid}/history", async (Guid id, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HistoryAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Read);
        Tag(app.MapGet(Tasks + "/{id:guid}/submissions", async (Guid id, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmissionsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.ViewEvidence);
        Tag(app.MapPost(Tasks + "/{id:guid}/assignment-check", async (Guid id, TaskAssignment body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CheckAssignmentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPost(Tasks + "/{id:guid}/assign", async (Guid id, TaskAssignment body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPost(Tasks + "/{id:guid}/reassign", async (Guid id, TaskReassignment body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReassignAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPost(Tasks + "/{id:guid}/comments", async (Guid id, TaskComment body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CommentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Read);

        // Status changes by managers and the creator (Build item 3); hold and resume are also the assignee's (online only)
        foreach (var (route, action, permission, command) in new (string, string, string, string?)[]
        {
            ("cancel", TaskActions.Cancel, TaskPermissions.Cancel, null),
            ("close", TaskActions.Close, TaskPermissions.Cancel, null),
            ("reopen", TaskActions.Reopen, TaskPermissions.Reopen, null),
            ("hold", TaskActions.Hold, TaskPermissions.Assign, TaskNames.HoldCommand),
            ("resume", TaskActions.Resume, TaskPermissions.Assign, TaskNames.ResumeCommand),
            ("acknowledge", TaskActions.Acknowledge, TaskPermissions.Update, TaskNames.AcknowledgeCommand),
            ("rework", TaskActions.Rework, TaskPermissions.Update, TaskNames.ReworkCommand),
        })
        {
            var endpoint = Tag(app.MapPost(Tasks + "/{id:guid}/" + route, async (Guid id, TaskAct body, ITaskService s, CancellationToken ct) =>
                PersonEndpoints.Answer(await s.ActAsync(id, action, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", permission);
            if (command is not null)
            {
                endpoint.WithMetadata(new MobileCommandMetadata(command));
            }
        }

        // The assignee's work (Build items 4, 5, 8): mobile commands
        Tag(app.MapPost(Tasks + "/{id:guid}/start", async (Guid id, TaskStart body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StartAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update)
            .WithMetadata(new MobileCommandMetadata(TaskNames.StartCommand));
        Tag(app.MapPost(Tasks + "/{id:guid}/progress", async (Guid id, TaskProgress body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProgressAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update)
            .WithMetadata(new MobileCommandMetadata(TaskNames.ProgressCommand));
        Tag(app.MapPost(Tasks + "/{id:guid}/checkpoints/{checkpointId:guid}/complete", async (Guid id, Guid checkpointId, TaskCheckpointDone body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompleteCheckpointAsync(id, checkpointId, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update)
            .WithMetadata(new MobileCommandMetadata(TaskNames.CheckpointCommand));
        Tag(app.MapPost(Tasks + "/{id:guid}/submit", async (Guid id, TaskSubmit body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update)
            .WithMetadata(new MobileCommandMetadata(TaskNames.SubmitCommand));
        Tag(app.MapPost(Tasks + "/{id:guid}/cannot-perform", async (Guid id, TaskCannotPerform body, ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CannotPerformAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update)
            .WithMetadata(new MobileCommandMetadata(TaskNames.CannotPerformCommand));

        Tag(app.MapGet("/api/hrm/task-blockers", async (ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BlockersAsync(ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Update);

        Tag(app.MapGet("/api/hrm/task-activities", async (ITaskService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActivitiesAsync(ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Create); // G11, FR-HRM-TFA-03

        // G11, FR-HRM-TFA-08: tasks that repeat
        Tag(app.MapGet("/api/hrm/task-recurrences", async ([FromQuery] Guid? companyId, ITaskRecurrenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPost("/api/hrm/task-recurrences", async (TaskRecurrenceWrite body, ITaskRecurrenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(null, body, ct).ConfigureAwait(false))), "create", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPut("/api/hrm/task-recurrences/{id:guid}", async (Guid id, TaskRecurrenceWrite body, ITaskRecurrenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapPost("/api/hrm/task-recurrences/{id:guid}/stop", async (Guid id, TaskRecurrenceStop body, ITaskRecurrenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StopAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);

        // Part b (S1.67b): the employee's own views, the supervisor's views, the map, the reports and "refresh assignees"
        Tag(app.MapGet(Tasks + "/{id:guid}/visibility", async (Guid id, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.VisibilityAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update);
        Tag(app.MapGet(Tasks + "/{id:guid}/my-locations", async (Guid id, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyLocationsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Update); // S1.70b: the phone's task map
        Tag(app.MapGet("/api/hrm/my/task-activity", async ([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] int? limit, [FromQuery] int? offset, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActivityAsync(null, from, to, limit, offset, ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Update);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/task-activity", async (Guid id, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] int? limit, [FromQuery] int? offset, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActivityAsync(id, from, to, limit, offset, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.AnalyticsIndividual);
        Tag(app.MapGet("/api/hrm/task-map", async ([AsParameters] TaskMapParameters p, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MapAsync(p.ToQuery(), ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.Map);
        Tag(app.MapPost(Tasks + "/{id:guid}/refresh-assignees", async (Guid id, TaskRefresh body, ITaskInsight s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RefreshAssigneesAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.tasks", TaskPermissions.Assign);
        Tag(app.MapGet("/api/hrm/task-reports/{code}", async (string code, [AsParameters] TaskReportParameters p, ITaskReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code.Replace('-', '_'), p.ToQuery(), ct).ConfigureAwait(false))), "catalog", "hrm.tasks", TaskPermissions.ReportsRead);

        // Field-duty assignments of attendance mode D (Build item 9)
        app.MapGet(Duty, async ([FromQuery] Guid? employmentId, [FromQuery] Guid? companyId, IFieldDutyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(employmentId, companyId, ct).ConfigureAwait(false)))
            .WithTags("hrm.field_duty_assignments").WithMetadata(new HrmEndpointMetadata("catalog", "hrm.field_duty_assignments", TaskPermissions.FieldDutyRead), Core);
        app.MapGet(Duty + "/sites", async ([FromQuery] Guid? companyId, IFieldDutyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SitesAsync(companyId, ct).ConfigureAwait(false)))
            .WithTags("hrm.field_duty_assignments").WithMetadata(new HrmEndpointMetadata("catalog", "hrm.field_duty_assignments", TaskPermissions.FieldDutyManage), Core);
        app.MapPost(Duty, async (FieldDutyWrite body, IFieldDutyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false)))
            .WithTags("hrm.field_duty_assignments").WithMetadata(new HrmEndpointMetadata("create", "hrm.field_duty_assignments", TaskPermissions.FieldDutyManage), Core);
        app.MapPost(Duty + "/{id:guid}/cancel", async (Guid id, FieldDutyCancel body, IFieldDutyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false)))
            .WithTags("hrm.field_duty_assignments").WithMetadata(new HrmEndpointMetadata("record_action", "hrm.field_duty_assignments", TaskPermissions.FieldDutyManage), Core);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}

/// <summary>The query of the task lists (FR-HRM-TFA-25, -45, -67).</summary>
public sealed record TaskListQuery(
    [FromQuery] Guid? CompanyId,
    [FromQuery] string? Status,
    [FromQuery] bool? Overdue,
    [FromQuery] Guid? EmploymentId,
    [FromQuery] string? TypeCode,
    [FromQuery] string? Search,
    [FromQuery] int? Limit,
    [FromQuery] int? Offset,
    [FromQuery] string? Priority = null,
    [FromQuery] DateOnly? DueFrom = null,
    [FromQuery] DateOnly? DueTo = null,
    [FromQuery] Guid? LocationId = null,
    [FromQuery] Guid? OrgUnitId = null,
    [FromQuery] Guid? AssignerUserId = null)
{
    public TaskQuery ToQuery() => new(CompanyId, Status, Overdue, EmploymentId, TypeCode, Search, Limit, Offset, Priority, DueFrom, DueTo, LocationId, OrgUnitId, AssignerUserId);
}

/// <summary>The query of the task map (FR-HRM-TFA-47, -52, -54).</summary>
public sealed record TaskMapParameters(
    [FromQuery] Guid? CompanyId,
    [FromQuery] Guid? LocationId,
    [FromQuery] Guid? OrgUnitId,
    [FromQuery] DateOnly? From,
    [FromQuery] DateOnly? To,
    [FromQuery] string? Result,
    [FromQuery] string? EventKind,
    [FromQuery] bool? Detail,
    [FromQuery] int? Limit,
    [FromQuery] bool? Senior = null)
{
    public TaskMapQuery ToQuery() => new(CompanyId, LocationId, OrgUnitId, From, To, Result, EventKind, Detail, Limit) { Senior = Senior == true };
}

/// <summary>The query of a task report (FR-HRM-TFA-55).</summary>
public sealed record TaskReportParameters(
    [FromQuery] Guid? CompanyId,
    [FromQuery] DateOnly? From,
    [FromQuery] DateOnly? To,
    [FromQuery] Guid? UnitId,
    [FromQuery] Guid? BranchId,
    [FromQuery] Guid? LocationId,
    [FromQuery] string? TypeCode,
    [FromQuery] Guid? EmploymentId,
    [FromQuery] string? GroupBy,
    [FromQuery] string? Search,
    [FromQuery] int? Limit,
    [FromQuery] int? Offset)
{
    public TaskReportQuery ToQuery() => new(CompanyId, From, To, UnitId, BranchId, LocationId, TypeCode, EmploymentId, GroupBy, Search, Limit, Offset);
}
