using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Tasks (slice S1.67a Build items 2 to 6; FR-HRM-TFA-01 to -36, -45 to -49, -53, -69; FR-XM-05, -32; R-990 to R-1009). Every status change goes through one place,
/// <see cref="TransitionAsync"/>: the task row is locked, the caller's roles are worked out (creator, assigner, an active assignee, a manager holding the transition's
/// permission whose data scope covers every assignee), the status model decides (<see cref="TaskStateMachine"/>), the condition of the row is checked, and the status,
/// the history row, the outbox event and, for a phone, the receipt are written in one transaction. The review's decisions come only through the workflow
/// (<see cref="TaskReviewHandler"/>).
/// <para>Who sees a task (R-992): a holder of <c>hrm.tasks.read</c> whose scope covers one of its assignees (or, for a draft, its company), its creator, its assigner,
/// its named reviewer, the person who has its review to decide, and its assignees. Anybody else gets "not found".</para>
/// </summary>
internal sealed partial class TaskService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ICallerAccess callerAccess,
    IFieldAccess fields,
    ICustomFieldValidator customFields,
    INumberAllocator numbers,
    EmploymentApplier applier,
    IWorkflowService workflow,
    IWorkflowRestart restart,
    IWorkflowQueries approvals,
    IApproverDirectory directory,
    ICurrentClientAction current,
    Erp.Kernel.Contracts.Metadata.IStatusModelRules statusRules,
    IClientActions actions,
    IRecordFiles files,
    IOptionListReader optionLists,
    AttendanceSettingReader settings,
    IApprovedLeaveDays leave,
    IEffectiveShiftReader shifts,
    TaskLocationCapture capture,
    IFieldEncryptorProvider keys,
    ISensitiveAccessLog accessLog,
    Erp.Kernel.Contracts.Org.IOrgStructure org) : ITaskService
{
    public const string Stale = "errors.data.concurrency";
    public const string GroupTask = "errors.hrm.task.group";
    public const string GroupCancelBlocked = "errors.hrm.task.group_cancel_blocked";
    public const string Changed = "errors.hrm.task.changed";

    private static readonly string[] CurrentEmployment = ["active", "on_notice"];

    private static TaskStateMachine Machine => TaskModel.Machine;

    private DbContextScopeSource Source => new(db);

    /// <summary>What a transition is working on: the locked task, its active assignees, the caller's roles, the model's row and the times.</summary>
    private sealed class Step
    {
        public required WorkTask Task { get; init; }

        public required List<TaskAssignee> Assignees { get; init; }

        public required TaskActorRoles Roles { get; init; }

        public required TaskTransition Transition { get; init; }

        /// <summary>The model with the customer's tightening, which decided this move (FR-KRN-MET-30).</summary>
        public required TaskStateMachine Model { get; init; }

        public required DateTimeOffset Now { get; init; }

        public required DateTimeOffset CapturedAt { get; init; }

        public string? Reason { get; init; }

        public string? Comment { get; init; }

        /// <summary>Set by a hook: extra members of the answer.</summary>
        public Dictionary<string, object?> Answer { get; } = new(StringComparer.Ordinal);

        /// <summary>Set by a hook: details of the status history row (ids and codes only).</summary>
        public Dictionary<string, object?> Details { get; } = new(StringComparer.Ordinal);

        public int? WorkMinutes { get; set; }

        /// <summary>The id of the status history row this move writes (a task event's location evidence names it).</summary>
        public required Guid ActivityId { get; init; }

        /// <summary>Writes that need the history row first (the location evidence of the event).</summary>
        public List<Func<CancellationToken, Task>> AfterApply { get; } = [];
    }

    /// <summary>
    /// The one way a task changes status. <paramref name="hook"/> runs after the model allowed the move and before anything is written: it checks the row's condition
    /// and may write more (a submission, a review, checkpoints); its refusal rolls everything back. A phone's queued action that meets a task changed meanwhile is
    /// answered as a conflict with the task's state (FR-HRM-OFF-07), keeping its text as a comment when <paramref name="keepAsComment"/> is given.
    /// </summary>
    private async Task<PeopleResult> TransitionAsync(Guid id, string action, string? reason, string? comment, long? rowVersion, Func<Step, CancellationToken, Task<PeopleResult?>>? hook,
        CancellationToken ct, string? keepAsComment = null, TaskActorRoles? extraRoles = null)
    {
        var machine = TaskModel.Adjusted(await statusRules.ReadAsync("hrm.task", ct).ConfigureAwait(false)); // FR-KRN-MET-30
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
            var task = await LockAsync(id, ct).ConfigureAwait(false);
            if (task is null)
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (!await CanReadAsync(task, ct).ConfigureAwait(false))
            {
                // A person taken off the task no longer reads it (review S1.67a M2); their phone's queued action is still answered as a conflict with its text kept (R-1007).
                answer = current.IsPresent && machine.Transitions.Any(t => t.Action == action) && await WasAssigneeAsync(task.Id, ct).ConfigureAwait(false)
                    ? await ConflictAsync(tx, task, keepAsComment, ct).ConfigureAwait(false)
                    : PeopleResult.NotFound;
                return;
            }

            if (task.IsGroup && action != TaskActions.Cancel)
            {
                answer = PeopleResult.Invalid(GroupTask);
                return;
            }

            var assignees = await ActiveAssigneesAsync(task.Id, ct).ConfigureAwait(false);
            var transition = machine.Find(action, task.Status);
            if (transition is null)
            {
                answer = current.IsPresent && machine.Transitions.Any(t => t.Action == action) && await IsOrWasAssigneeAsync(task.Id, ct).ConfigureAwait(false) // review S1.67a L8
                    ? await ConflictAsync(tx, task, keepAsComment, ct).ConfigureAwait(false)
                    : PeopleResult.Invalid(machine.Decide(action, task.Status, TaskActorRoles.Of(), reason, comment).Error!);
                return;
            }

            var roles = await RolesAsync(task, assignees, transition.Permission, ct).ConfigureAwait(false);
            if (extraRoles is not null)
            {
                roles = new TaskActorRoles(roles.Roles.Union(extraRoles.Roles).ToHashSet(StringComparer.Ordinal));
            }

            if (current.IsPresent && transition.Actors.Contains(TaskActors.Assignee) && !roles.Has(TaskActors.Assignee) && await WasAssigneeAsync(task.Id, ct).ConfigureAwait(false))
            {
                answer = await ConflictAsync(tx, task, keepAsComment, ct).ConfigureAwait(false); // reassigned while the phone was offline
                return;
            }

            var decision = machine.Decide(action, task.Status, roles, reason, comment);
            if (!decision.Allowed)
            {
                answer = decision.Error == TaskStateMachine.ActorNotAllowed ? PeopleResult.Forbidden(decision.Error) : PeopleResult.Invalid(decision.Error!);
                return;
            }

            if (rowVersion is { } v && v != task.RowVersion)
            {
                answer = PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["status"] = task.Status, ["rowVersion"] = task.RowVersion });
                return;
            }

            if (task.IsGroup && action == TaskActions.Cancel)
            {
                // With cancel switched off for a status (FR-KRN-MET-30) a group is not cancelled around the rule: nothing is left open unsaid (review S1.74 part c1 M4).
                var open = await db.Set<WorkTask>().AsNoTracking()
                    .Where(c => c.ParentTaskId == task.Id && c.Status != TaskStatuses.Closed && c.Status != TaskStatuses.Completed && c.Status != TaskStatuses.Rejected)
                    .Select(c => c.Status).ToListAsync(ct).ConfigureAwait(false);
                // Only a move the customer switched off blocks: a status with no cancel in the product's own model (submitted, returned) stays open, as before (M6).
                var blocked = open.Count(s => machine.Find(TaskActions.Cancel, s) is null && Machine.Find(TaskActions.Cancel, s) is not null);
                if (blocked > 0)
                {
                    answer = PeopleResult.Invalid(GroupCancelBlocked);
                    return;
                }
            }

            var now = clock.UtcNow;
            var step = new Step
            {
                Task = task,
                Assignees = assignees,
                Roles = roles,
                Transition = decision.Transition!,
                Model = machine,
                Now = now,
                CapturedAt = current.IsPresent ? current.EffectiveCaptureAt : now,
                Reason = reason,
                Comment = comment,
                ActivityId = TaskIds.Next(now),
            };
            if (hook is not null && await hook(step, ct).ConfigureAwait(false) is { } refusal)
            {
                answer = refusal;
                return;
            }

            await ApplyAsync(step, ct).ConfigureAwait(false);
            var receipt = current.IsPresent
                ? await actions.RecordAsync(tx.GetDbTransaction(), ClientActionResult.Accepted(task.Id.ToString("D")), ct).ConfigureAwait(false)
                : null;
            await tx.CommitAsync(ct).ConfigureAwait(false);
            var body = await BodyAsync(task, ct).ConfigureAwait(false);
            body["receipt"] = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web);
            foreach (var (k, value) in step.Answer)
            {
                body[k] = JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web);
            }

            answer = new PeopleResult(PeopleOutcome.Done, Body: body);
        }).ConfigureAwait(false);
        return await RecordedAsync(answer!, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A phone's refusal that carries facts for the person (a location refusal's result and distance; S1.64b pattern): its receipt is recorded here, after the refused work
    /// was rolled back, so the answer to this call and to every retry of its key keeps the facts. Other refusals are recorded by the receipt filter itself.
    /// </summary>
    private async Task<PeopleResult> RecordedAsync(PeopleResult answer, CancellationToken ct)
    {
        if (!current.IsPresent || answer.Outcome is not (PeopleOutcome.Invalid or PeopleOutcome.Forbidden or PeopleOutcome.Conflict) || answer.Extensions is null
            || answer.Extensions.ContainsKey("receipt") || !answer.Extensions.ContainsKey("distanceM"))
        {
            return answer;
        }

        var status = answer.Outcome switch { PeopleOutcome.Forbidden => 403, PeopleOutcome.Conflict => 409, _ => 400 };
        var reference = answer.Extensions["distanceM"] is decimal d ? "distance_m=" + d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : null;
        ClientActionReceipt? receipt = null;
        db.ChangeTracker.Clear();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Rejected, status, reference, answer.Error), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var extensions = new Dictionary<string, object?>(answer.Extensions, StringComparer.Ordinal) { ["receipt"] = receipt };
        return answer with { Extensions = extensions };
    }

    /// <summary>Writes the move the model allowed: status, closure, the times, the history row and the event.</summary>
    private async Task ApplyAsync(Step step, CancellationToken ct)
    {
        var task = step.Task;
        var t = step.Transition;
        var from = task.Status;
        task.Status = t.To;
        task.ClosureReason = t.Closure;
        switch (t.To)
        {
            case TaskStatuses.Acknowledged:
                task.AcknowledgedAt = step.CapturedAt;
                break;
            case TaskStatuses.InProgress when from == TaskStatuses.Acknowledged:
                task.StartedAt = step.CapturedAt;
                break;
            case TaskStatuses.Submitted:
                task.SubmittedAt = step.CapturedAt;
                break;
            case TaskStatuses.Completed:
                task.CompletedAt = step.Now;
                break;
            case TaskStatuses.Closed:
                task.ClosedAt = step.Now;
                break;
        }

        if (t.To == TaskStatuses.InProgress && from == TaskStatuses.Completed)
        {
            task.CompletedAt = null; // reopened: a new transition, never an edit of the history (FR-XM-05)
        }

        EmploymentApplier.Bump(task, step.Now, actor.UserId);
        TaskHistory.Add(db, task, "status", actor.UserId, step.CapturedAt, step.Now, step.Now, from, t.To, step.Reason, step.Comment, workMinutes: step.WorkMinutes,
            details: step.Details.Count == 0 ? new { action = t.Action } : step.Details.Append(new("action", t.Action)).ToDictionary(),
            deviceId: current.IsPresent ? current.DeviceId : null, clientKey: current.IsPresent ? current.Key : null, id: step.ActivityId);
        TaskHistory.Raise(db, t.To == TaskStatuses.Closed ? TaskNames.ClosedEvent : t.To == TaskStatuses.Submitted ? TaskNames.SubmittedEvent : "hrm.task.status_changed", task, step.Now,
            actor.UserId, new Dictionary<string, object?> { ["from"] = from, ["to"] = t.To, ["action"] = t.Action });

        // Cancelling a group cancels its open instances with the same reason (the group's own row is the one the assigner cancels).
        if (task.IsGroup && t.To == TaskStatuses.Closed)
        {
            var children = await db.Set<WorkTask>().Where(c => c.ParentTaskId == task.Id && c.Status != TaskStatuses.Closed && c.Status != TaskStatuses.Completed && c.Status != TaskStatuses.Rejected)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var child in children)
            {
                if (step.Model.Find(TaskActions.Cancel, child.Status) is { } cancel)
                {
                    var was = child.Status;
                    child.Status = cancel.To;
                    child.ClosureReason = cancel.Closure;
                    child.ClosedAt = step.Now;
                    EmploymentApplier.Bump(child, step.Now, actor.UserId);
                    TaskHistory.Add(db, child, "status", actor.UserId, step.CapturedAt, step.Now, step.Now, was, cancel.To, step.Reason, null, details: new { action = TaskActions.Cancel, group = task.Id });
                    TaskHistory.Raise(db, TaskNames.ClosedEvent, child, step.Now, actor.UserId, new Dictionary<string, object?> { ["from"] = was, ["to"] = cancel.To });
                }
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        foreach (var after in step.AfterApply)
        {
            await after(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A phone's queued action that met a task changed meanwhile (cancelled, reassigned, held, decided; FR-HRM-OFF-07): the server's version wins. The action's text is
    /// kept as a comment of the task (nothing silently lost) and the answer is a conflict with the task's state, recorded as such for the key.
    /// </summary>
    private async Task<PeopleResult> ConflictAsync(IDbContextTransaction tx, WorkTask task, string? keepAsComment, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (!string.IsNullOrWhiteSpace(keepAsComment))
        {
            TaskHistory.Add(db, task, "comment", actor.UserId, current.EffectiveCaptureAt, now, now, comment: keepAsComment, details: new { kept_from = "offline_action", command = current.Command },
                deviceId: current.DeviceId, clientKey: current.Key);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Conflict, 409, task.Id.ToString("D"), Changed), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return PeopleResult.Conflict(Changed, new Dictionary<string, object?>
        {
            ["status"] = task.Status,
            ["closureReason"] = task.ClosureReason,
            ["rowVersion"] = task.RowVersion,
            ["keptAsComment"] = !string.IsNullOrWhiteSpace(keepAsComment),
            ["receipt"] = receipt,
        });
    }

    // ================================================================== access

    private async Task<WorkTask?> LockAsync(Guid id, CancellationToken ct) =>
        await db.Set<WorkTask>().FromSqlInterpolated($"select * from hrm.tasks where id = {id} for update").FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private Task<List<TaskAssignee>> ActiveAssigneesAsync(Guid taskId, CancellationToken ct) =>
        db.Set<TaskAssignee>().Where(a => a.TaskId == taskId && a.Active).ToListAsync(ct);

    /// <summary>Whether the caller works on the task or did (review S1.67a L8: only they get a queued action's conflict answer with its text kept).</summary>
    private Task<bool> IsOrWasAssigneeAsync(Guid taskId, CancellationToken ct) =>
        db.Set<TaskAssignee>().AnyAsync(a => a.TaskId == taskId && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.UserRef == actor.UserId), ct);

    private Task<bool> WasAssigneeAsync(Guid taskId, CancellationToken ct) =>
        db.Set<TaskAssignee>().AnyAsync(a => a.TaskId == taskId && !a.Active && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.UserRef == actor.UserId), ct);

    /// <summary>The caller's roles for a transition: creator, assigner and manager need the transition's permission; an assignee needs <c>hrm.tasks.update</c>.</summary>
    private async Task<TaskActorRoles> RolesAsync(WorkTask task, List<TaskAssignee> assignees, string? permission, CancellationToken ct)
    {
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var holds = permission is not null && await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);
        if (task.CreatedBy == actor.UserId && await permissions.HasPermissionAsync(TaskPermissions.Create, ct).ConfigureAwait(false) && (permission is null || holds))
        {
            roles.Add(TaskActors.Creator);
        }

        if (task.AssignerUserId == actor.UserId && holds)
        {
            roles.Add(TaskActors.Assigner);
        }

        if (assignees.Count > 0 && await permissions.HasPermissionAsync(TaskPermissions.Update, ct).ConfigureAwait(false))
        {
            var ids = assignees.Select(a => a.EmploymentId).ToList();
            if (await db.Set<Employment>().AnyAsync(e => ids.Contains(e.Id) && e.UserRef == actor.UserId, ct).ConfigureAwait(false))
            {
                roles.Add(TaskActors.Assignee);
            }
        }

        if (holds && await CoversAsync(task, assignees, TaskScope.ActionOf(permission!), ct).ConfigureAwait(false))
        {
            roles.Add(TaskActors.Manager);
        }

        return new TaskActorRoles(roles);
    }

    /// <summary>True when the caller's scope for the action covers every person the task is for (a group: its instances' people; a draft: its company and unit).</summary>
    private async Task<bool> CoversAsync(WorkTask task, IReadOnlyList<TaskAssignee> assignees, string action, CancellationToken ct)
    {
        var people = assignees.ToList();
        if (task.IsGroup)
        {
            people = await db.Set<TaskAssignee>().AsNoTracking().Where(a => a.Active && db.Set<WorkTask>().Any(c => c.Id == a.TaskId && c.ParentTaskId == task.Id)).ToListAsync(ct).ConfigureAwait(false);
        }

        if (people.Count == 0)
        {
            return await scope.AllowsAsync(task, WorkTaskAccess.Scope, action, Source, ct).ConfigureAwait(false);
        }

        foreach (var a in people)
        {
            if (!await scope.AllowsAsync(a, TaskScope.Assignees, action, Source, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the caller may see the task at all (R-992).</summary>
    private async Task<bool> CanReadAsync(WorkTask task, CancellationToken ct)
    {
        if (task.CreatedBy == actor.UserId || task.AssignerUserId == actor.UserId)
        {
            return true;
        }

        var group = task.IsGroup ? task.Id : (Guid?)null;
        // Only active assignees (R-992; review S1.67a M2): a person taken off the task no longer reads it.
        var people = db.Set<TaskAssignee>().AsNoTracking().Where(a => a.Active && (a.TaskId == task.Id || (group != null && db.Set<WorkTask>().Any(c => c.Id == a.TaskId && c.ParentTaskId == group))));
        if (await people.AnyAsync(a => db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.UserRef == actor.UserId), ct).ConfigureAwait(false))
        {
            return true;
        }

        if (task.ReviewerEmploymentId is { } reviewer && await db.Set<Employment>().AnyAsync(e => e.Id == reviewer && e.UserRef == actor.UserId, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (await permissions.HasPermissionAsync(TaskPermissions.Read, ct).ConfigureAwait(false))
        {
            var scoped = await scope.ApplyAsync(people, TaskScope.Assignees, "read", Source, ct).ConfigureAwait(false);
            if (await scoped.AnyAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            if (!await people.AnyAsync(ct).ConfigureAwait(false) && await scope.AllowsAsync(task, WorkTaskAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return await IsReviewingAsync(task, ct).ConfigureAwait(false);
    }

    /// <summary>True when the caller has the task's review to decide (the workflow's open task names them, or they act for the one it names).</summary>
    private async Task<bool> IsReviewingAsync(WorkTask task, CancellationToken ct) =>
        task.WorkflowInstanceId is { } instance
        && (await approvals.OpenApprovalsOfAsync(actor.UserId, db.Database.CurrentTransaction?.GetDbTransaction(), ct).ConfigureAwait(false)).TasksToDecide
            .Any(t => t.InstanceId == instance && t.DocumentType == TaskNames.ReviewDocumentType);

    /// <summary>The caller's current employments (for "my tasks" and the assignee's own actions).</summary>
    private Task<List<Guid>> MyEmploymentsAsync(CancellationToken ct) =>
        db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentEmployment.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct);

    private static Dictionary<string, string[]> Error(string field, string key) => new(StringComparer.Ordinal) { [field] = [key] };

    private static JsonDocument Doc(object value) => JsonSerializer.SerializeToDocument(value, JsonSerializerOptions.Web);
}
