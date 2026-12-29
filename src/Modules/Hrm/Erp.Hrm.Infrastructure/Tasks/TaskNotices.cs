using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>The notice codes of field tasks (the catalogue entries of <c>Access/notification-events.json</c>, R-1050).</summary>
internal static class TaskNoticeKinds
{
    public const string Assigned = "assigned";
    public const string Reassigned = "reassigned";
    public const string Comment = "comment";
    public const string Approved = "approved";
    public const string Returned = "returned";
    public const string Rejected = "rejected";

    /// <summary>The notice an unacknowledged-task, deadline or overdue reminder raises (the reminder kind is the notice code).</summary>
    public static string Of(string reminderKind) => reminderKind;
}

/// <summary>
/// Writes the notice of a task: one outbox event per recipient (a user), which the notification consumer turns into the message by the customer's texts. A notice
/// names the task number, its title, the due date and a link: never a position, an evidence file, a reason or a comment (slice S1.67b item 11; FR-HRM-TFA-61).
/// </summary>
internal static class TaskNoticeWriter
{
    public static void Raise(HrmDbContext db, string kind, WorkTask task, Guid user, DateTimeOffset now, Guid actor, string? dueDate, string? assigneeNo = null)
    {
        var extra = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["user_id"] = user,
            ["title"] = task.Title,
            ["due_date"] = dueDate ?? string.Empty,
        };
        if (assigneeNo is not null)
        {
            extra["assignee_no"] = assigneeNo;
        }

        TaskHistory.Raise(db, TaskNames.NoticePrefix + kind, task, now, actor, extra);
    }

    /// <summary>A repeating task's day that made no task: its owner is told, with no name, title or reason (G11); the page says why.</summary>
    public static void RepeatFailed(HrmDbContext db, TaskRecurrence rule, DateTimeOffset now, Guid actor) =>
        db.Add(new Erp.Hrm.Domain.Generated.OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = TaskNames.NoticePrefix + "repeat_failed",
            AggregateType = TaskNames.AggregateType,
            AggregateId = rule.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?> { ["user_id"] = rule.OwnerUserId, ["company_id"] = rule.CompanyId, ["link"] = "/tasks" }),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });

    /// <summary>The company-local due date as <c>yyyy-MM-dd</c> (empty when the task has none).</summary>
    public static string DueDate(DateTimeOffset? dueAt, TimeZoneInfo zone) =>
        dueAt is { } due ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty;
}

/// <summary>
/// The consumer <c>hrm.task_notices</c> (slice S1.67b item 11; FR-HRM-TFA-61, NTF-02; R-1050): turns the task events of part a into notices for the people they concern,
/// on the event's transaction. <c>hrm.task.assigned</c>: the new assignees are told (a person a task was taken from is told it was reassigned); <c>hrm.task.reviewed</c>:
/// the active assignees are told approved, returned for rework or rejected; <c>hrm.task.commented</c>: the other side of the conversation is told (a note for reviewers
/// goes to the reviewer and the assigner, never to the assignee). A person without a user link is not notified (R-141). The author of a comment is never notified of it.
/// </summary>
public sealed class TaskNoticeConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => "hrm.task_notices";

    public bool Accepts(string eventType) => eventType is TaskNames.AssignedEvent or TaskNames.ReviewedEvent or TaskNames.CommentedEvent;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var payload = message.Payload;
        if (!payload.TryGetProperty("task_id", out var idElement) || !Guid.TryParse(idElement.GetString(), out var taskId))
        {
            return;
        }

        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g)
            ? g : PublicRequestActor.SystemUserId;
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return;
        }

        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
        var zone = await applier.ZoneAsync(task.CompanyId, cancellationToken).ConfigureAwait(false);
        var due = TaskNoticeWriter.DueDate(task.DueAt, zone);
        var now = clock.UtcNow;
        var ct = cancellationToken;

        switch (message.EventType)
        {
            case TaskNames.AssignedEvent:
                var added = Guids(payload, "employment_ids");
                foreach (var user in await UsersAsync(db, added, ct).ConfigureAwait(false))
                {
                    TaskNoticeWriter.Raise(db, TaskNoticeKinds.Assigned, task, user, now, actor, due);
                }

                if (payload.TryGetProperty("reassigned_from", out var from) && from.ValueKind == JsonValueKind.String && Guid.TryParse(from.GetString(), out var previous))
                {
                    foreach (var user in await UsersAsync(db, [previous], ct).ConfigureAwait(false))
                    {
                        TaskNoticeWriter.Raise(db, TaskNoticeKinds.Reassigned, task, user, now, actor, due);
                    }
                }

                break;
            case TaskNames.ReviewedEvent:
                var kind = payload.TryGetProperty("to", out var to) ? to.GetString() switch
                {
                    TaskStatuses.Completed => TaskNoticeKinds.Approved,
                    TaskStatuses.Returned => TaskNoticeKinds.Returned,
                    TaskStatuses.Rejected => TaskNoticeKinds.Rejected,
                    _ => null,
                } : null;
                if (kind is null)
                {
                    break;
                }

                foreach (var user in await ActiveAssigneeUsersAsync(db, task.Id, ct).ConfigureAwait(false))
                {
                    TaskNoticeWriter.Raise(db, kind, task, user, now, actor, due);
                }

                break;
            case TaskNames.CommentedEvent:
                var reviewersOnly = payload.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "reviewers";
                var recipients = new HashSet<Guid>();
                if (!reviewersOnly)
                {
                    recipients.UnionWith(await ActiveAssigneeUsersAsync(db, task.Id, ct).ConfigureAwait(false));
                }

                if (task.AssignerUserId is { } assigner)
                {
                    recipients.Add(assigner);
                }

                if (task.ReviewerEmploymentId is { } reviewer)
                {
                    recipients.UnionWith(await UsersAsync(db, [reviewer], ct).ConfigureAwait(false));
                }

                recipients.Remove(actor);
                foreach (var user in recipients.Order())
                {
                    TaskNoticeWriter.Raise(db, TaskNoticeKinds.Comment, task, user, now, actor, due);
                }

                break;
            default:
                break;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static List<Guid> Guids(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? [.. array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out _)).Select(e => Guid.Parse(e.GetString()!))]
            : [];

    /// <summary>The users the employments are linked to, in a stable order (R-141: no link, no notice).</summary>
    internal static async Task<List<Guid>> UsersAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id) && e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().OrderBy(u => u).ToListAsync(ct).ConfigureAwait(false);

    internal static async Task<List<Guid>> ActiveAssigneeUsersAsync(HrmDbContext db, Guid taskId, CancellationToken ct)
    {
        var ids = await db.Set<TaskAssignee>().AsNoTracking().Where(x => x.TaskId == taskId && x.Active).Select(x => x.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        return await UsersAsync(db, ids, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The hourly job <c>hrm.task_reminders</c> (slice S1.67b item 11; FR-HRM-TFA-18, -50, -61; NTF-10; R-1051): for each company that licenses tasks, an open task whose
/// assignee has not acknowledged it reminds them after <c>hrm.tfa.ack_reminder_hours</c> and tells the person who assigned it and the assignee's line manager after
/// <c>hrm.tfa.ack_escalation_hours</c>; a task reminds before its due time (<c>hrm.tfa.deadline_reminder_hours</c>) and, once overdue, tells the assignee and the supervisors.
/// Each goes once per task and assignee (<c>hrm.task_reminders</c>). A reminder to the assignee waits while they are on approved leave or it is their rest day or a holiday;
/// an escalation never waits. Nothing is reassigned, cancelled or approved by the job. With a setting at 0 its reminder is not sent; the overdue notice always is.
/// </summary>
internal sealed class TaskReminderJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.task_reminders";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var leave = job.Services.GetRequiredService<IApprovedLeaveDays>();
        var shifts = job.Services.GetRequiredService<IEffectiveShiftReader>();
        var raised = new Dictionary<string, int>(StringComparer.Ordinal);
        var open = TaskReminderRulesData.Acting;

        Guid? after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<WorkTask>().Where(t => !t.IsGroup && open.Contains(t.Status));
                if (start is { } cursor)
                {
                    query = query.Where(t => t.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(t => t.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                if (page.Count == 0)
                {
                    return;
                }

                var ids = page.Select(t => t.Id).ToList();
                var assignees = await db.Set<TaskAssignee>().AsNoTracking().Where(x => ids.Contains(x.TaskId) && x.Active).ToListAsync(ct).ConfigureAwait(false);
                var done = (await db.Set<TaskReminder>().AsNoTracking().Where(r => ids.Contains(r.TaskId)).Select(r => new { r.TaskId, r.EmploymentId, r.Kind }).ToListAsync(ct).ConfigureAwait(false))
                    .GroupBy(r => (r.TaskId, r.EmploymentId)).ToDictionary(g => g.Key, g => g.Select(r => r.Kind).ToHashSet(StringComparer.Ordinal));
                var employments = await db.Set<Employment>().AsNoTracking().Where(e => assignees.Select(x => x.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
                var settingsOf = new Dictionary<Guid, TaskReminderSettings>();
                var zones = new Dictionary<Guid, TimeZoneInfo>();
                foreach (var task in page)
                {
                    after = task.Id;
                    if (!settingsOf.TryGetValue(task.CompanyId, out var settings))
                    {
                        settingsOf[task.CompanyId] = settings = new TaskReminderSettings(
                            await IntAsync(context, HrmSettingKeys.HrmTfaAckReminderHours, task.CompanyId, ct).ConfigureAwait(false),
                            await IntAsync(context, HrmSettingKeys.HrmTfaAckEscalationHours, task.CompanyId, ct).ConfigureAwait(false),
                            await IntAsync(context, HrmSettingKeys.HrmTfaDeadlineReminderHours, task.CompanyId, ct).ConfigureAwait(false));
                        zones[task.CompanyId] = await applier.ZoneAsync(task.CompanyId, ct).ConfigureAwait(false);
                    }

                    var today = await context.TodayAsync(applier, task.CompanyId, ct).ConfigureAwait(false);
                    var due = TaskNoticeWriter.DueDate(task.DueAt, zones[task.CompanyId]);
                    foreach (var assignee in assignees.Where(x => x.TaskId == task.Id))
                    {
                        if (!employments.TryGetValue(assignee.EmploymentId, out var employment) || employment.Status is not ("active" or "on_notice"))
                        {
                            continue;
                        }

                        var already = done.GetValueOrDefault((task.Id, assignee.EmploymentId)) ?? [];
                        var kinds = TaskReminderRules.Due(new TaskReminderFacts(task.Status, assignee.CreatedAt, task.DueAt), settings, context.Now, already);
                        if (kinds.Count == 0)
                        {
                            continue;
                        }

                        var working = await WorkingDayAsync(leave, shifts, assignee.EmploymentId, today, ct).ConfigureAwait(false);
                        foreach (var kind in kinds)
                        {
                            if (TaskReminderKinds.ForAssignee(kind) && !working)
                            {
                                continue; // waits for the next working day: not recorded, so the next run raises it (NTF-10)
                            }

                            var users = TaskReminderKinds.ForAssignee(kind)
                                ? (employment.UserRef is { } own ? [own] : [])
                                : await SupervisorsAsync(db, task, assignee.EmploymentId, today, ct).ConfigureAwait(false);
                            foreach (var user in users)
                            {
                                TaskNoticeWriter.Raise(db, TaskNoticeKinds.Of(kind), task, user, context.Now, context.Actor, due, TaskReminderKinds.ForAssignee(kind) ? null : employment.EmployeeNo);
                            }

                            db.Add(new TaskReminder
                            {
                                Id = Guid.CreateVersion7(context.Now),
                                CompanyId = task.CompanyId,
                                TaskId = task.Id,
                                EmploymentId = assignee.EmploymentId,
                                Kind = kind,
                                RaisedAt = context.Now,
                                CreatedAt = context.Now,
                                CreatedBy = context.Actor,
                            });
                            raised[kind] = raised.GetValueOrDefault(kind) + 1;
                        }
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", "task reminders raised: " + (raised.Count == 0 ? "none" : string.Join(", ", raised.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key} {k.Value}"))), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> IntAsync(DocumentJobContext context, string key, Guid company, CancellationToken ct)
    {
        var value = await context.SettingAsync(key, company, ct).ConfigureAwait(false);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    }

    /// <summary>The person is at work on the day: no approved leave, and the day is neither their weekly off nor a holiday (a day nobody planned counts as a working day).</summary>
    private static async Task<bool> WorkingDayAsync(IApprovedLeaveDays leave, IEffectiveShiftReader shifts, Guid employmentId, DateOnly day, CancellationToken ct)
    {
        if ((await leave.ForAsync(employmentId, day, day, ct).ConfigureAwait(false)).Count > 0)
        {
            return false;
        }

        return await shifts.ReadAsync(employmentId, day, ct).ConfigureAwait(false) is not { } shift
            || (shift.DayType != DayTypes.WeeklyOff && shift.DayType != DayTypes.Holiday);
    }

    /// <summary>The person who assigned the task and the assignee's line manager (R-220: a manager without a user link is not named), once each.</summary>
    private static async Task<List<Guid>> SupervisorsAsync(HrmDbContext db, WorkTask task, Guid employmentId, DateOnly today, CancellationToken ct)
    {
        var users = new HashSet<Guid>();
        if (task.AssignerUserId is { } assigner)
        {
            users.Add(assigner);
        }

        if (await DocumentJobContext.ManagerUserAsync(db, employmentId, today, ct).ConfigureAwait(false) is { } manager)
        {
            users.Add(manager);
        }

        return [.. users.Order()];
    }
}

/// <summary>The statuses in which a person must act, as the job's query reads them (a constant list, so the query translates).</summary>
internal static class TaskReminderRulesData
{
    public static readonly string[] Acting = [TaskStatuses.Assigned, TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.Returned];
}
