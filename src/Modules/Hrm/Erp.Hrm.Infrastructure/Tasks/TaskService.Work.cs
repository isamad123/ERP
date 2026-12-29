using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The assignee's work and the managers' status changes (slice S1.67a Build items 3 to 5 and 8; FR-HRM-TFA-19, -26 to -32, -34 to -36, OFF-03 to -07). The assignee's
/// actions are mobile commands (S1.61b): sent with <c>Idempotency-Key</c> they record a receipt in their own transaction, replays answer the first result, and an action
/// queued offline against a task that changed meanwhile is answered as a conflict with the task's state, its text kept as a comment.
/// </summary>
internal sealed partial class TaskService
{
    public const string WorkflowOnly = "errors.hrm.task.review_through_workflow";
    public const string DependencyOpen = "errors.hrm.task.dependency_open";
    public const string Incomplete = "errors.hrm.task.submission_incomplete";
    public const string FileInvalid = "errors.hrm.task.evidence_file_invalid";
    public const string RecipientRequired = "errors.hrm.task.recipient_name_required";
    public const string BlockerInvalid = "errors.hrm.task.blocker_invalid";
    public const string CommentRequired = TaskStateMachine.CommentRequired;
    public const string NotWorking = "errors.hrm.task.not_in_progress";
    public const string CheckpointDone = "errors.hrm.task.checkpoint_done";
    public const string ResubmitByRequester = "errors.hrm.task.resubmit_by_requester";

    /// <summary>The history reason (a text key) of a returned review closed because the task changed hands (review S1.67a M1).</summary>
    private const string ReviewRestartReason = "hrm.task.review_restarted";
    public const string MinutesInvalid = "errors.hrm.task.work_minutes_invalid";

    private static readonly string[] CleanOrScanning = ["clean", "uploading"];

    public Task<PeopleResult> ActAsync(Guid id, string action, TaskAct act, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(act);
        if (action is TaskActions.Approve or TaskActions.Return or TaskActions.Reject)
        {
            return Task.FromResult(PeopleResult.Forbidden(WorkflowOnly)); // TFA-24: a review decision is the workflow's
        }

        return TaskModel.TextActions.Contains(action)
            ? TransitionAsync(id, action, act.Reason, act.Comment, act.RowVersion, null, cancellationToken)
            : Task.FromResult(PeopleResult.Invalid(TaskStateMachine.Unknown));
    }

    public Task<PeopleResult> StartAsync(Guid id, TaskStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        return TransitionAsync(id, TaskActions.Start, null, null, start.RowVersion, async (step, ct) =>
        {
            // TFA-06: a task that waits for others starts only when every one of them is completed.
            if (step.Task.BlockStart)
            {
                var ids = step.Task.DependsOn.Deserialize<List<Guid>>() ?? [];
                if (await db.Set<WorkTask>().AnyAsync(t => ids.Contains(t.Id) && t.Status != TaskStatuses.Completed && !(t.Status == TaskStatuses.Closed && t.ClosureReason == "completed_archived"), ct).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(DependencyOpen);
                }
            }

            return await LocationStepAsync(step, TaskEventKinds.Start, start.Location, ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<PeopleResult> ProgressAsync(Guid id, TaskProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (progress.WorkMinutes is { } m && m is < 0 or > 100_000)
        {
            return PeopleResult.Fields(Error("workMinutes", MinutesInvalid));
        }

        if (progress.Comment is { Length: > TaskStateMachine.MaxText })
        {
            return PeopleResult.Fields(Error("comment", TaskStateMachine.TextTooLong));
        }

        return await WorkAsync(id, TaskEventKinds.Progress, progress.Location, progress.Comment, async (task, employmentId, activityId, judged, now, captured, ct) =>
        {
            TaskHistory.Add(db, task, "progress", actor.UserId, captured, ReceivedAt(now), now, comment: progress.Comment, workMinutes: progress.WorkMinutes,
                details: new { answers = progress.Answers, location = judged.Decision?.Result, flagged = judged.Decision?.Flagged, distance_m = judged.Decision?.DistanceM },
                deviceId: current.IsPresent ? current.DeviceId : null, clientKey: current.IsPresent ? current.Key : null, id: activityId);
            await Task.CompletedTask.ConfigureAwait(false);
            return null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CompleteCheckpointAsync(Guid id, Guid checkpointId, TaskCheckpointDone done, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(done);
        if (done.Note is { Length: > TaskStateMachine.MaxText })
        {
            return PeopleResult.Fields(Error("note", TaskStateMachine.TextTooLong));
        }

        return await WorkAsync(id, TaskEventKinds.Checkpoint, done.Location, done.Note, async (task, employmentId, activityId, judged, now, captured, ct) =>
        {
            var all = await db.Set<TaskCheckpoint>().Where(c => c.TaskId == task.Id).OrderBy(c => c.SortOrder).ToListAsync(ct).ConfigureAwait(false);
            var cp = all.FirstOrDefault(c => c.Id == checkpointId);
            if (cp is null)
            {
                return PeopleResult.NotFound;
            }

            if (cp.CompletedAt is not null)
            {
                return PeopleResult.Conflict(CheckpointDone);
            }

            if (!TaskRules.MayComplete(task.CheckpointsOrdered, [.. all.Select(c => new TaskCheckpointState(c.SortOrder, c.Required, c.CompletedAt is not null))], cp.SortOrder))
            {
                return PeopleResult.Invalid(TaskRules.CheckpointOutOfOrder);
            }

            cp.CompletedAt = captured;
            cp.CompletedBy = actor.UserId;
            cp.Note = Clean(done.Note);
            cp.ActivityId = activityId;
            EmploymentApplier.Bump(cp, now, actor.UserId);
            TaskHistory.Add(db, task, "checkpoint", actor.UserId, captured, ReceivedAt(now), now, comment: done.Note,
                details: new { checkpoint_id = cp.Id, sort_order = cp.SortOrder, location = judged.Decision?.Result, flagged = judged.Decision?.Flagged, distance_m = judged.Decision?.DistanceM },
                deviceId: current.IsPresent ? current.DeviceId : null, clientKey: current.IsPresent ? current.Key : null, id: activityId);
            return null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(Guid id, TaskSubmit submit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submit);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (submit.Summary is { Length: > 20_000 })
        {
            errors["summary"] = [TaskStateMachine.TextTooLong];
        }

        if (submit.WorkMinutes is { } m && m is < 0 or > 100_000)
        {
            errors["workMinutes"] = [MinutesInvalid];
        }

        if (submit.RecipientName is { } name && name.Trim().Length is 0 or > 200)
        {
            errors["recipientName"] = [RecipientRequired];
        }

        if (submit.FileIds is { Count: > 100 })
        {
            errors["fileIds"] = [FileInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // A submission whose review an administrator cancelled is sent to review again as it stands (the status model has no move out of submitted for the assignee).
        var stored = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (stored is { Status: TaskStatuses.Submitted, WorkflowInstanceId: null })
        {
            return await RestartReviewAsync(id, cancellationToken).ConfigureAwait(false);
        }

        return await TransitionAsync(id, TaskActions.Submit, null, null, submit.RowVersion, async (step, ct) =>
        {
            var task = step.Task;
            var employmentId = await AssigneeEmploymentAsync(step.Assignees, ct).ConfigureAwait(false);
            var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            var assigneeUsers = await AssigneeUsersAsync(step.Assignees, ct).ConfigureAwait(false);
            var taskFiles = await files.CurrentDetailsAsync(TaskNames.OwnerType, task.Id, tx, ct).ConfigureAwait(false);
            var evidence = taskFiles.Where(f => assigneeUsers.Contains(f.UploadedBy) && CleanOrScanning.Contains(f.Status)
                && f.DocumentType is TaskNames.EvidencePhoto or TaskNames.EvidenceDocument).ToList();
            if (submit.FileIds is { Count: > 0 } chosen)
            {
                if (chosen.Any(c => evidence.All(f => f.Id != c)))
                {
                    return PeopleResult.Fields(Error("fileIds", FileInvalid));
                }

                evidence = [.. evidence.Where(f => chosen.Contains(f.Id))];
            }

            var signature = submit.SignatureFileId is { } sid ? taskFiles.FirstOrDefault(f => f.Id == sid) : null;
            if (submit.SignatureFileId is not null && (signature is null || signature.DocumentType != TaskNames.Signature || !assigneeUsers.Contains(signature.UploadedBy)
                || !CleanOrScanning.Contains(signature.Status) || !signature.ContentType.StartsWith("image/", StringComparison.Ordinal)))
            {
                return PeopleResult.Fields(Error("signatureFileId", FileInvalid));
            }

            if (signature is not null && string.IsNullOrWhiteSpace(submit.RecipientName))
            {
                return PeopleResult.Fields(Error("recipientName", RecipientRequired)); // a signature is kept with the signer's typed name (slice finding 5)
            }

            var checkpoints = await db.Set<TaskCheckpoint>().AsNoTracking().Where(c => c.TaskId == task.Id)
                .Select(c => new TaskCheckpointState(c.SortOrder, c.Required, c.CompletedAt != null)).ToListAsync(ct).ConfigureAwait(false);
            var rules = TaskEvidenceRules.Parse(task.EvidenceRules.RootElement).Rules;
            var missing = TaskRules.Missing(rules, new TaskSubmissionFacts(checkpoints,
                evidence.Count(f => f.DocumentType == TaskNames.EvidencePhoto && f.ContentType is "image/jpeg" or "image/png"), evidence.Count(f => f.DocumentType == TaskNames.EvidenceDocument), // review S1.67a L1: a photograph is a cleaned picture
                signature is not null, !string.IsNullOrWhiteSpace(submit.Summary), submit.WorkMinutes is not null));
            if (missing.Count > 0)
            {
                return PeopleResult.Invalid(Incomplete) with { Extensions = new Dictionary<string, object?> { ["missing"] = missing } }; // TFA-19, the same check on a queued replay
            }

            var location = await LocationStepAsync(step, TaskEventKinds.Submission, submit.Location, ct, employmentId).ConfigureAwait(false);
            if (location is not null)
            {
                return location;
            }

            var revision = await db.Set<TaskSubmission>().CountAsync(s => s.TaskId == task.Id, ct).ConfigureAwait(false) + 1;
            var submission = new TaskSubmission
            {
                Id = Guid.CreateVersion7(step.Now),
                CompanyId = task.CompanyId,
                TaskId = task.Id,
                RevisionNo = revision,
                SubmittedAt = step.CapturedAt,
                SubmittedBy = actor.UserId,
                EmploymentId = employmentId,
                Summary = Clean(submit.Summary),
                WorkMinutes = submit.WorkMinutes,
                Answers = submit.Answers is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } a ? JsonDocument.Parse(a.GetRawText()) : null,
                FileIds = Doc(evidence.Select(f => f.Id).ToList()),
                RecipientName = signature is null ? null : submit.RecipientName!.Trim(),
                SignatureFileId = signature?.Id,
                SignedAt = signature is null ? null : step.CapturedAt,
                Status = "submitted",
                CreatedAt = step.Now,
                CreatedBy = actor.UserId,
                UpdatedAt = step.Now,
                UpdatedBy = actor.UserId,
            };
            db.Add(submission);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // FR-XM-05, review S1.67a M3: what a submission carried stays as it was sent; its files and signature are put on legal hold in the same transaction, so
            // the kernel refuses to delete or replace them after a return or a reopen.
            List<Guid> sent = [.. evidence.Select(f => f.Id)];
            if (signature is not null)
            {
                sent.Add(signature.Id);
            }

            await files.HoldAsync(sent, $"{TaskNames.OwnerType}/{task.Id}/submission/{revision}", tx, ct).ConfigureAwait(false);
            step.WorkMinutes = submit.WorkMinutes;
            step.Details["submission_id"] = submission.Id;
            step.Details["revision"] = revision;
            step.Details["files"] = evidence.Count;
            step.Answer["submissionId"] = submission.Id;

            // TFA-24: the review is the workflow's. The submitter is the requester; after rework the same request goes round again (resubmission).
            var started = await ReviewAsync(task, submission, employmentId, revision, tx, ct).ConfigureAwait(false);
            if (started.Refusal is not null)
            {
                return started.Refusal;
            }

            task.WorkflowInstanceId = started.InstanceId;
            return null;
        }, cancellationToken, keepAsComment: submit.Summary).ConfigureAwait(false);
    }

    public async Task<PeopleResult> BlockersAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(TaskPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var items = await optionLists.ItemsAsync(TaskNames.BlockerList, true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = items.OrderBy(i => i.Seq).Select(i => new { code = i.Code, label = new { en = i.Label.En, ur = i.Label.Ur } }) });
    }

    public async Task<PeopleResult> ActivitiesAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(TaskPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var items = await optionLists.ItemsAsync(TaskNames.ActivityList, true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = items.OrderBy(i => i.Seq).Select(i => new { code = i.Code, label = new { en = i.Label.En, ur = i.Label.Ur } }) });
    }

    public async Task<PeopleResult> CannotPerformAsync(Guid id, TaskCannotPerform report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Comment is { Length: > TaskStateMachine.MaxText })
        {
            return PeopleResult.Fields(Error("comment", TaskStateMachine.TextTooLong));
        }

        var items = await optionLists.ItemsAsync(TaskNames.BlockerList, true, cancellationToken).ConfigureAwait(false);
        if (report.Blocker is null || items.All(i => i.Code != report.Blocker))
        {
            return PeopleResult.Fields(Error("blocker", BlockerInvalid));
        }

        return await WorkAsync(id, null, null, report.Comment, async (task, employmentId, activityId, judged, now, captured, ct) =>
        {
            task.BlockedReason = report.Blocker;
            EmploymentApplier.Bump(task, now, actor.UserId);
            TaskHistory.Add(db, task, "cannot_perform", actor.UserId, captured, ReceivedAt(now), now, reason: report.Blocker, comment: report.Comment, details: new { blocker = report.Blocker },
                deviceId: current.IsPresent ? current.DeviceId : null, clientKey: current.IsPresent ? current.Key : null, id: activityId);
            TaskHistory.Raise(db, TaskNames.CannotPerformEvent, task, now, actor.UserId, new Dictionary<string, object?> { ["blocker"] = report.Blocker, ["assigner_user_id"] = task.AssignerUserId });
            await Task.CompletedTask.ConfigureAwait(false);
            return null;
        }, cancellationToken, statuses: [TaskStatuses.Assigned, TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.OnHold, TaskStatuses.Returned]).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CommentAsync(Guid id, TaskComment comment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comment);
        if (string.IsNullOrWhiteSpace(comment.Text) || comment.Text.Length > TaskStateMachine.MaxText)
        {
            return PeopleResult.Fields(Error("text", CommentRequired));
        }

        var visibility = comment.Visibility ?? "all";
        if (visibility is not ("all" or "reviewers"))
        {
            return PeopleResult.Fields(Error("visibility", "errors.data.invalid_request"));
        }

        var task = await db.Set<WorkTask>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var assignees = await ActiveAssigneesAsync(task.Id, cancellationToken).ConfigureAwait(false);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        if (visibility == "reviewers" && assignees.Any(a => mine.Contains(a.EmploymentId)))
        {
            return PeopleResult.Forbidden(); // an assignee writes to everyone; only the others may write a note the assignee does not see
        }

        var now = clock.UtcNow;
        var row = TaskHistory.Add(db, task, "comment", actor.UserId, now, now, now, comment: comment.Text, visibility: visibility);
        TaskHistory.Raise(db, TaskNames.CommentedEvent, task, now, actor.UserId, new Dictionary<string, object?> { ["visibility"] = visibility }); // ids and codes only: the notice names no text (S1.67b)
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, taskId = task.Id, visibility, at = now });
    }

    // ================================================================== helpers

    /// <summary>
    /// A piece of the assignee's work that does not change the status (progress, a checkpoint, a "cannot be performed" report): the task locked, the caller an active
    /// assignee with <c>hrm.tasks.update</c>, the task in progress (or the listed statuses), the location judged when the event captures one, the history written and,
    /// for a phone, the receipt recorded, in one transaction.
    /// </summary>
    private async Task<PeopleResult> WorkAsync(Guid id, string? eventKind, TaskLocationWrite? location, string? text,
        Func<WorkTask, Guid, Guid, TaskLocationJudged, DateTimeOffset, DateTimeOffset, CancellationToken, Task<PeopleResult?>> work, CancellationToken ct, string[]? statuses = null)
    {
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var task = await LockAsync(id, ct).ConfigureAwait(false);
            if (task is null)
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (!await CanReadAsync(task, ct).ConfigureAwait(false))
            {
                // Review S1.67a M2: a former assignee no longer reads the task; their phone's queued work is a conflict with its text kept (R-1007).
                answer = current.IsPresent && await WasAssigneeAsync(task.Id, ct).ConfigureAwait(false) ? await ConflictAsync(tx, task, text, ct).ConfigureAwait(false) : PeopleResult.NotFound;
                return;
            }

            var assignees = await ActiveAssigneesAsync(task.Id, ct).ConfigureAwait(false);
            var roles = await RolesAsync(task, assignees, null, ct).ConfigureAwait(false);
            var allowed = statuses ?? [TaskStatuses.InProgress];
            if (!roles.Has(TaskActors.Assignee) || !allowed.Contains(task.Status))
            {
                answer = current.IsPresent && (roles.Has(TaskActors.Assignee) || await WasAssigneeAsync(task.Id, ct).ConfigureAwait(false))
                    ? await ConflictAsync(tx, task, text, ct).ConfigureAwait(false)
                    : roles.Has(TaskActors.Assignee) ? PeopleResult.Conflict(NotWorking) : PeopleResult.Forbidden(TaskStateMachine.ActorNotAllowed);
                return;
            }

            var now = clock.UtcNow;
            var captured = current.IsPresent ? current.EffectiveCaptureAt : now;
            var employmentId = await AssigneeEmploymentAsync(assignees, ct).ConfigureAwait(false);
            var activityId = TaskIds.Next(now);
            var day = await TodayAsync(task.CompanyId, captured, ct).ConfigureAwait(false);
            var judged = eventKind is null ? TaskLocationJudged.NotChecked
                : await capture.JudgeAsync(task, employmentId, eventKind, location, day, captured, ct).ConfigureAwait(false);
            if (judged.Refusal is not null)
            {
                answer = judged.Refusal;
                return;
            }

            if (await work(task, employmentId, activityId, judged, now, captured, ct).ConfigureAwait(false) is { } refusal)
            {
                answer = refusal;
                return;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (eventKind is not null)
            {
                await capture.WriteAsync(task, employmentId, eventKind, activityId, day, captured, now, judged, ct).ConfigureAwait(false);
            }

            var receipt = current.IsPresent ? await actions.RecordAsync(tx.GetDbTransaction(), ClientActionResult.Accepted(activityId.ToString("D"), 201), ct).ConfigureAwait(false) : null;
            await tx.CommitAsync(ct).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Created, Body: new
            {
                taskId = task.Id,
                activityId,
                status = task.Status,
                capturedAt = captured,
                receivedAt = ReceivedAt(now),
                location = Location(judged),
                receipt,
            });
        }).ConfigureAwait(false);
        return await RecordedAsync(answer!, ct).ConfigureAwait(false);
    }

    /// <summary>The location step of a status change (start, submission): judged before anything is written, its evidence written after the history row.</summary>
    private async Task<PeopleResult?> LocationStepAsync(Step step, string eventKind, TaskLocationWrite? location, CancellationToken ct, Guid? employment = null)
    {
        var employmentId = employment ?? await AssigneeEmploymentAsync(step.Assignees, ct).ConfigureAwait(false);
        var day = await TodayAsync(step.Task.CompanyId, step.CapturedAt, ct).ConfigureAwait(false);
        var judged = await capture.JudgeAsync(step.Task, employmentId, eventKind, location, day, step.CapturedAt, ct).ConfigureAwait(false);
        if (judged.Refusal is not null)
        {
            return judged.Refusal;
        }

        if (judged.Checked)
        {
            step.Details["location"] = judged.Decision!.Result;
            step.Details["flagged"] = judged.Decision.Flagged;
            step.Details["distance_m"] = judged.Decision.DistanceM;
            step.Answer["location"] = Location(judged);
            step.AfterApply.Add(c => capture.WriteAsync(step.Task, employmentId, eventKind, step.ActivityId, day, step.CapturedAt, step.Now, judged, c));
        }

        return null;
    }

    private static object? Location(TaskLocationJudged judged) => judged.Checked
        ? new { checkedAt = true, result = judged.Decision!.Result, flagged = judged.Decision.Flagged, distanceM = judged.Decision.DistanceM }
        : null;

    private DateTimeOffset ReceivedAt(DateTimeOffset now) => current.IsPresent ? current.ReceivedAt : now;

    /// <summary>The caller's own active assignment of the task (several employments of one person: the first).</summary>
    private async Task<Guid> AssigneeEmploymentAsync(IReadOnlyList<TaskAssignee> assignees, CancellationToken ct)
    {
        var ids = assignees.Select(a => a.EmploymentId).ToList();
        return await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserRef == actor.UserId).OrderBy(e => e.EmployeeNo).Select(e => e.Id).FirstAsync(ct).ConfigureAwait(false);
    }

    private async Task<HashSet<Guid>> AssigneeUsersAsync(IReadOnlyList<TaskAssignee> assignees, CancellationToken ct)
    {
        var ids = assignees.Select(a => a.EmploymentId).ToList();
        var users = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserRef != null).Select(e => e.UserRef!.Value).ToListAsync(ct).ConfigureAwait(false);
        return [.. users];
    }

    /// <summary>
    /// Opens the review of a submission (document type <c>hrm.task_review</c>; FR-HRM-TFA-24, -20, FR-XM-32, R-997): the reviewer is the named one, else by the task's
    /// rule the submitter's line manager or the assigner; once the returns reach <c>hrm.tfa.rework_limit</c>, that person's own manager. The subjects the engine never
    /// lets decide are the active assignees (FR-XM-32; review S1.67a M5, coordinator's ruling: the creator and the assigner are subjects only when they also work on
    /// the task, so a supervisor reviews work they handed to someone else); a reviewer who is a subject is left out (the step then falls back to HR administrators).
    /// After a return, the same request goes round again; when the person submitting is not the one who submitted before, or the assignees changed since, the
    /// returned request is closed and a new one opened with today's subjects (review S1.67a M1; kernel <see cref="IWorkflowRestart"/>).
    /// </summary>
    private async Task<(Guid? InstanceId, PeopleResult? Refusal)> ReviewAsync(WorkTask task, TaskSubmission submission, Guid employmentId, int revision, System.Data.Common.DbTransaction tx, CancellationToken ct)
    {
        var today = await TodayAsync(task.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var assignees = await db.Set<TaskAssignee>().AsNoTracking().Where(a => a.TaskId == task.Id && a.Active).Select(a => a.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var assigneeUsers = await db.Set<Employment>().AsNoTracking().Where(e => assignees.Contains(e.Id) && e.UserRef != null).Select(e => e.UserRef!.Value).ToListAsync(ct).ConfigureAwait(false);
        var subjects = assigneeUsers.Distinct().ToList(); // review S1.67a M5 (coordinator's ruling): the people who did the work never decide it
        Guid? reviewer = task.ReviewerRule switch
        {
            "named" when task.ReviewerEmploymentId is { } named => await db.Set<Employment>().AsNoTracking().Where(e => e.Id == named).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false),
            "assigner" => task.AssignerUserId,
            _ => (await directory.ManagersOfSubjectAsync(employmentId.ToString("D"), 1, today, ct).ConfigureAwait(false)).Order().Cast<Guid?>().FirstOrDefault(),
        };
        if (task.ReviewerEmploymentId is { } namedReviewer && task.ReviewerRule != "named")
        {
            reviewer = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == namedReviewer).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? reviewer;
        }

        var limit = await settings.IntAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmTfaReworkLimit, task.CompanyId, 0, ct).ConfigureAwait(false);
        if (limit > 0 && task.ReworkCount >= limit && reviewer is { } current_)
        {
            reviewer = (await directory.ManagersAsync(current_, 1, today, ct).ConfigureAwait(false)).Order().Cast<Guid?>().FirstOrDefault(); // TFA-20: the next reviewer up
        }

        if (reviewer is { } r && subjects.Contains(r))
        {
            reviewer = null;
        }

        var employeeNo = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.EmployeeNo).FirstAsync(ct).ConfigureAwait(false);
        var typeCode = await db.Set<TaskType>().AsNoTracking().Where(t => t.Id == task.TypeId).Select(t => t.Code).FirstAsync(ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(task.CompanyId.ToString()),
            ["task_no"] = JsonSerializer.SerializeToElement(task.TaskNo),
            ["title"] = JsonSerializer.SerializeToElement(task.Title),
            ["task_type"] = JsonSerializer.SerializeToElement(typeCode),
            ["assignee"] = JsonSerializer.SerializeToElement(actor.UserId.ToString()),
            ["employment"] = JsonSerializer.SerializeToElement(employmentId.ToString()),
            ["employee_no"] = JsonSerializer.SerializeToElement(employeeNo),
            ["revision"] = JsonSerializer.SerializeToElement(revision),
            ["rework_count"] = JsonSerializer.SerializeToElement(task.ReworkCount),
        };
        if (reviewer is { } person)
        {
            values["reviewer"] = JsonSerializer.SerializeToElement(person.ToString());
        }

        try
        {
            var previous = revision > 1 && task.WorkflowInstanceId is not null
                ? await db.Set<TaskSubmission>().AsNoTracking().Where(s => s.TaskId == task.Id && s.RevisionNo == revision - 1).FirstOrDefaultAsync(ct).ConfigureAwait(false)
                : null;
            var start = new WorkflowStartRequest(TaskNames.ReviewDocumentType, task.Id, task.CompanyId, subjects, values);
            WorkflowStarted started;
            if (previous is not { Status: "returned" })
            {
                started = await workflow.StartAsync(start, tx, ct).ConfigureAwait(false);
            }
            else if (previous.SubmittedBy != actor.UserId
                || await db.Set<TaskAssignee>().AsNoTracking().AnyAsync(a => a.TaskId == task.Id
                    && (a.CreatedAt > previous.SubmittedAt || (a.EndedAt != null && a.EndedAt > previous.SubmittedAt)), ct).ConfigureAwait(false))
            {
                started = await restart.RestartReturnedAsync(start, ReviewRestartReason, tx, ct).ConfigureAwait(false); // the task changed hands since the return
            }
            else
            {
                started = await workflow.ResubmitAsync(TaskNames.ReviewDocumentType, task.Id, values, tx, ct).ConfigureAwait(false);
            }

            return (started.InstanceId, null);
        }
        catch (WorkflowException e) when (e.ErrorKey == "errors.workflow.not_requester")
        {
            return (null, PeopleResult.Forbidden(ResubmitByRequester)); // the engine lets only the requester resubmit (S1.10 Q7): in shared mode the first submitter resubmits
        }
    }

    /// <summary>Sends a submission back to review when an administrator cancelled its review (the task stays submitted; the same submission goes round again).</summary>
    private async Task<PeopleResult> RestartReviewAsync(Guid id, CancellationToken ct)
    {
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var task = await LockAsync(id, ct).ConfigureAwait(false);
            if (task is null || !await CanReadAsync(task, ct).ConfigureAwait(false))
            {
                answer = PeopleResult.NotFound;
                return;
            }

            var assignees = await ActiveAssigneesAsync(task.Id, ct).ConfigureAwait(false);
            var roles = await RolesAsync(task, assignees, null, ct).ConfigureAwait(false);
            if (task.Status != TaskStatuses.Submitted || task.WorkflowInstanceId is not null || !roles.Has(TaskActors.Assignee))
            {
                answer = roles.Has(TaskActors.Assignee) ? PeopleResult.Conflict(TaskStateMachine.NotAllowedFromStatus) : PeopleResult.Forbidden(TaskStateMachine.ActorNotAllowed);
                return;
            }

            var submission = await db.Set<TaskSubmission>().Where(s => s.TaskId == task.Id).OrderByDescending(s => s.RevisionNo).FirstAsync(ct).ConfigureAwait(false);
            var started = await ReviewAsync(task, submission, submission.EmploymentId, submission.RevisionNo, tx.GetDbTransaction(), ct).ConfigureAwait(false);
            if (started.Refusal is not null)
            {
                answer = started.Refusal;
                return;
            }

            var now = clock.UtcNow;
            task.WorkflowInstanceId = started.InstanceId;
            EmploymentApplier.Bump(task, now, actor.UserId);
            TaskHistory.Add(db, task, "flag", actor.UserId, now, now, now, details: new { review_restarted = true, submission_id = submission.Id });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var receipt = current.IsPresent ? await actions.RecordAsync(tx.GetDbTransaction(), ClientActionResult.Accepted(task.Id.ToString("D")), ct).ConfigureAwait(false) : null;
            await tx.CommitAsync(ct).ConfigureAwait(false);
            var body = await BodyAsync(task, ct).ConfigureAwait(false);
            body["receipt"] = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web);
            answer = new PeopleResult(PeopleOutcome.Done, Body: body);
        }).ConfigureAwait(false);
        return answer!;
    }
}
