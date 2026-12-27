using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The end of a task's review (document type <c>hrm.task_review</c>, slice S1.67a Build item 6; FR-HRM-TFA-20, -24, -48, FR-XM-32, R-997), on the deciding transaction under
/// the task's row lock, through the same status model as every other move (actor reviewer). Approved: completed. Returned: back for rework with the reviewer's comment
/// (required) and one more return counted. Rejected: rejected with the reason (required). Withdrawn by the person who submitted: refused (only the reviewer decides a
/// submission); cancelled by an administrator: the task stays submitted without a review and its assignee sends it again. A decision that no longer meets a task in
/// review (another decision came first) changes nothing.
/// </summary>
internal sealed class TaskReviewHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public const string NotWithdrawable = "errors.hrm.task.review_not_withdrawable";

    public string DocumentType => TaskNames.ReviewDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var task = await db.Set<WorkTask>().FromSqlInterpolated($"select * from hrm.tasks where id = {outcome.DocumentId} for update")
            .FirstOrDefaultAsync(t => t.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        var submission = await db.Set<TaskSubmission>().Where(s => s.TaskId == task.Id).OrderByDescending(s => s.RevisionNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (outcome.WasReturned && task.WorkflowInstanceId == outcome.InstanceId)
        {
            task.WorkflowInstanceId = null; // sent back and then cancelled: the next time the work is handed in, a new review starts
            EmploymentApplier.Bump(task, clock.UtcNow, outcome.DecidedBy);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (task.Status != TaskStatuses.Submitted || task.WorkflowInstanceId != outcome.InstanceId || submission is null)
        {
            return; // decided meanwhile, or a request this task no longer waits for
        }

        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Cancelled)
        {
            if (outcome.DecidedBy == submission.SubmittedBy || outcome.ActingFor == submission.SubmittedBy)
            {
                throw new WorkflowException(NotWithdrawable);
            }

            task.WorkflowInstanceId = null;
            EmploymentApplier.Bump(task, now, outcome.DecidedBy);
            TaskHistory.Add(db, task, "flag", outcome.DecidedBy, now, now, now, details: new { review_cancelled = true, instance_id = outcome.InstanceId });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var action = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => TaskActions.Approve,
            WorkflowOutcomes.Returned => TaskActions.Return,
            _ => TaskActions.Reject,
        };
        var decision = TaskModel.Machine.Decide(action, task.Status, TaskActorRoles.Of(TaskActors.Reviewer), outcome.Comment, outcome.Comment);
        if (!decision.Allowed)
        {
            throw new WorkflowException(decision.Error!); // a return needs a comment, a rejection a reason (TFA-17)
        }

        var t = decision.Transition!;
        var from = task.Status;
        task.Status = t.To;
        switch (t.To)
        {
            case TaskStatuses.Completed:
                task.CompletedAt = now;
                submission.Status = "approved";
                break;
            case TaskStatuses.Returned:
                task.ReworkCount++;
                submission.Status = "returned"; // the same request goes round again when the assignee resubmits
                break;
            default:
                submission.Status = "rejected";
                break;
        }

        if (t.To != TaskStatuses.Returned)
        {
            task.WorkflowInstanceId = null;
        }

        submission.DecidedAt = now;
        submission.DecidedBy = outcome.DecidedBy;
        submission.DecisionComment = string.IsNullOrWhiteSpace(outcome.Comment) ? null : outcome.Comment.Trim();
        EmploymentApplier.Bump(submission, now, outcome.DecidedBy);
        EmploymentApplier.Bump(task, now, outcome.DecidedBy);
        TaskHistory.Add(db, task, "status", outcome.DecidedBy, now, now, now, from, t.To,
            reason: t.To == TaskStatuses.Rejected ? outcome.Comment : null, comment: t.To == TaskStatuses.Rejected ? null : outcome.Comment,
            details: new { action, submission_id = submission.Id, revision = submission.RevisionNo, acting_for = outcome.ActingFor, rework_count = task.ReworkCount });
        TaskHistory.Raise(db, TaskNames.ReviewedEvent, task, now, outcome.DecidedBy, new Dictionary<string, object?> { ["from"] = from, ["to"] = t.To, ["outcome"] = outcome.Outcome });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The files of a task (owner type <c>hrm.tasks</c>, R-995; FR-HRM-TFA-05, -29, -46, -64): reference documents of the assigner and the assignee's evidence, uploaded through
/// <c>/api/doc/attachments</c> or the phone's chunked uploads. Read by everyone who sees the task's evidence; written by the creator and assigner while the task is open
/// (reference documents) and by its active assignees while they work on it (evidence); the photographs lose their metadata at upload (the position lives only in the
/// task's location evidence). Every file is sensitive, so every download is in the access log.
/// </summary>
internal sealed class TaskFileOwner(HrmDbContext db, ICurrentActor actor, IServiceProvider services) : IAttachmentOwner, IImageMetadataStrippingOwner, ISensitiveFilesOwner
{
    private static readonly string[] Working = [TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.Returned];
    private static readonly string[] OpenForReference = [TaskStatuses.Draft, TaskStatuses.Assigned, TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.OnHold, TaskStatuses.Returned];

    public string OwnerType => TaskNames.OwnerType;

    public bool StripsImageMetadata => true;

    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return null;
        }

        var tasks = (TaskService)services.GetRequiredService<ITaskService>();
        var evidence = await tasks.MaySeeEvidenceAsync(task, cancellationToken).ConfigureAwait(false);
        var assignee = await db.Set<TaskAssignee>().AsNoTracking()
            .AnyAsync(a => a.TaskId == task.Id && a.Active && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.UserRef == actor.UserId), cancellationToken).ConfigureAwait(false);
        var owner = task.CreatedBy == actor.UserId || task.AssignerUserId == actor.UserId;
        var canRead = evidence || owner || assignee;
        var canWrite = (assignee && Working.Contains(task.Status)) || (owner && OpenForReference.Contains(task.Status));
        return new AttachmentOwnerAccess(task.CompanyId, canRead, canWrite, canRead);
    }
}

/// <summary>
/// The job <c>hrm.task_auto_close</c> (daily; FR-HRM-TFA-21, R-1001): an approved task is closed by the system (closure completed and archived) once
/// <c>hrm.tfa.auto_close_days</c> of its company have passed since its approval. The setting has no default: unset, nothing is closed.
/// </summary>
internal sealed class TaskAutoCloseJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.task_auto_close";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var closed = 0;
        var settings = job.Services.GetRequiredService<ISettings>();
        var (reader, _) = context.OpenReader();
        List<Guid> companies;
        await using (reader)
        {
            companies = await reader.Set<WorkTask>().AsNoTracking().Where(t => t.Status == TaskStatuses.Completed).Select(t => t.CompanyId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var company in companies)
        {
            var days = await settings.GetAsync(HrmSettingKeys.HrmTfaAutoCloseDays, new SettingContext(company, null), cancellationToken).ConfigureAwait(false);
            if (days.Value.ValueKind != JsonValueKind.Number || days.Value.GetInt32() <= 0)
            {
                continue;
            }

            var before = context.Now.AddDays(-days.Value.GetInt32());
            var read = Documents.DocumentJobContext.Chunk;
            while (read == Documents.DocumentJobContext.Chunk)
            {
                await job.CommitChunkAsync(async (connection, transaction, ct) =>
                {
                    var (db, _) = context.Open(connection);
                    await using var __ = db;
                    await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                    var due = await db.Set<WorkTask>().FromSqlInterpolated($"select * from hrm.tasks where company_id = {company} and status = 'completed' and completed_at <= {before} order by id limit {Documents.DocumentJobContext.Chunk} for update skip locked")
                        .ToListAsync(ct).ConfigureAwait(false);
                    read = due.Count;
                    foreach (var task in due)
                    {
                        var decision = TaskModel.Machine.Decide(TaskActions.Close, task.Status, TaskActorRoles.Of(TaskActors.System), null, null);
                        if (!decision.Allowed)
                        {
                            continue;
                        }

                        task.Status = decision.Transition!.To;
                        task.ClosureReason = decision.Transition.Closure;
                        task.ClosedAt = context.Now;
                        EmploymentApplier.Bump(task, context.Now, context.Actor);
                        TaskHistory.Add(db, task, "status", null, context.Now, context.Now, context.Now, TaskStatuses.Completed, task.Status, details: new { action = TaskActions.Close, automatic = true, days = days.Value.GetInt32() });
                        TaskHistory.Raise(db, TaskNames.ClosedEvent, task, context.Now, context.Actor, new Dictionary<string, object?> { ["from"] = TaskStatuses.Completed, ["to"] = task.Status, ["automatic"] = true });
                        closed++;
                    }

                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }, null, null, cancellationToken).ConfigureAwait(false);
            }
        }

        await job.LogAsync("info", $"tasks closed: {closed}", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// An assignee who leaves (FR-HRM-TFA-23, R-1005): on <c>hrm.employee_separated</c> every open task the employment is an active assignee of is flagged for reassignment
/// (<c>reassign_flagged_at</c>, a history row and the event <c>hrm.task.reassign_flagged</c> for the assigner); nothing is reassigned or cancelled by itself.
/// </summary>
public sealed class TaskSeparationConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => "hrm.task_separation";

    public bool Accepts(string eventType) => eventType == EmploymentEvents.EmployeeSeparated;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var employmentId = message.Payload.GetProperty("employmentId").GetGuid();
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : PublicRequestActor.SystemUserId;
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var open = TaskModel.Machine.Open.ToList();
        var tasks = await db.Set<WorkTask>().Where(t => open.Contains(t.Status) && t.ReassignFlaggedAt == null
            && db.Set<TaskAssignee>().Any(x => x.TaskId == t.Id && x.Active && x.EmploymentId == employmentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        foreach (var task in tasks)
        {
            task.ReassignFlaggedAt = now;
            EmploymentApplier.Bump(task, now, actor);
            TaskHistory.Add(db, task, "flag", null, now, now, now, details: new { reassign = true, employment_id = employmentId, reason = "separated" });
            TaskHistory.Raise(db, TaskNames.ReassignFlaggedEvent, task, now, actor, new Dictionary<string, object?> { ["employment_id"] = employmentId, ["assigner_user_id"] = task.AssignerUserId });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
