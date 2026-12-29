using System.Globalization;

namespace Erp.Hrm.Application.Tasks;

/// <summary>The reminders and escalations of field tasks, each raised once per task and assignee (slice S1.67b; FR-HRM-TFA-18, -50, -61; R-1051).</summary>
public static class TaskReminderKinds
{
    public const string AckReminder = "ack_reminder";
    public const string AckEscalation = "ack_escalation";
    public const string DeadlineReminder = "deadline_reminder";
    public const string Overdue = "overdue";
    public const string OverdueEscalation = "overdue_escalation";

    public static IReadOnlyList<string> All { get; } = [AckReminder, AckEscalation, DeadlineReminder, Overdue, OverdueEscalation];

    /// <summary>The kinds that go to the assignee: they wait for a working day (approved leave, rest day or holiday, NTF-10). An escalation goes to the supervisor and never waits.</summary>
    public static bool ForAssignee(string kind) => kind is AckReminder or DeadlineReminder or Overdue;
}

/// <summary>One active assignee's task as the reminder rules see it.</summary>
public sealed record TaskReminderFacts(string Status, DateTimeOffset AssignedAt, DateTimeOffset? DueAt);

/// <summary>The three reminder settings of the task's company; 0 means not set (R-1000: no number has a default).</summary>
public sealed record TaskReminderSettings(int AckReminderHours, int AckEscalationHours, int DeadlineReminderHours);

/// <summary>Which reminders a task is due for now (pure; the job asks, writes and records them).</summary>
public static class TaskReminderRules
{
    /// <summary>The statuses in which the assignee is the one who must act: reminders stop on hold, in review and once decided.</summary>
    private static readonly string[] Acting = [TaskStatuses.Assigned, TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.Returned];

    public static bool IsActing(string status) => Acting.Contains(status, StringComparer.Ordinal);

    /// <summary>
    /// The kinds due at <paramref name="now"/>, not already raised (<paramref name="already"/>). An unacknowledged task reminds after the first setting and tells the
    /// supervisor after the second; a task due soon reminds once; an overdue task is reported to its assignee and to the supervisor, and the deadline reminder is then
    /// no longer sent (a late job run gives the nearest stage only).
    /// </summary>
    public static IReadOnlyList<string> Due(TaskReminderFacts facts, TaskReminderSettings settings, DateTimeOffset now, IReadOnlyCollection<string> already)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(already);
        var due = new List<string>();
        if (!IsActing(facts.Status))
        {
            return due;
        }

        if (facts.Status == TaskStatuses.Assigned)
        {
            if (settings.AckReminderHours > 0 && now >= facts.AssignedAt.AddHours(settings.AckReminderHours) && !already.Contains(TaskReminderKinds.AckReminder))
            {
                due.Add(TaskReminderKinds.AckReminder);
            }

            if (settings.AckEscalationHours > 0 && now >= facts.AssignedAt.AddHours(settings.AckEscalationHours) && !already.Contains(TaskReminderKinds.AckEscalation))
            {
                due.Add(TaskReminderKinds.AckEscalation);
            }
        }

        if (facts.DueAt is { } dueAt)
        {
            if (now > dueAt)
            {
                if (!already.Contains(TaskReminderKinds.Overdue))
                {
                    due.Add(TaskReminderKinds.Overdue);
                }

                if (!already.Contains(TaskReminderKinds.OverdueEscalation))
                {
                    due.Add(TaskReminderKinds.OverdueEscalation);
                }
            }
            else if (settings.DeadlineReminderHours > 0 && now >= dueAt.AddHours(-settings.DeadlineReminderHours) && !already.Contains(TaskReminderKinds.DeadlineReminder))
            {
                due.Add(TaskReminderKinds.DeadlineReminder);
            }
        }

        return due;
    }
}

/// <summary>The task reports and dashboards of section 13A.2 (slice S1.67b; FR-HRM-TFA-55 to -58, RPT-06; R-1055).</summary>
public static class TaskReportCodes
{
    public const string AssignmentCompletion = "assignment_completion";
    public const string Overdue = "overdue";
    public const string EmployeeActivity = "employee_activity";
    public const string DepartmentPerformance = "department_performance";
    public const string FieldActivityArea = "field_activity_area";
    public const string CompletionTurnaround = "completion_turnaround";
    public const string ReviewTurnaround = "review_turnaround";

    public static IReadOnlyList<string> All { get; } =
        [AssignmentCompletion, Overdue, EmployeeActivity, DepartmentPerformance, FieldActivityArea, CompletionTurnaround, ReviewTurnaround];

    /// <summary>The column <c>group</c> a report may be grouped by; the first is the default.</summary>
    public static IReadOnlyList<string> GroupsOf(string code) => code switch
    {
        AssignmentCompletion => ["employee", "department", "manager", "type", "month"],
        DepartmentPerformance => ["department", "location"],
        FieldActivityArea => ["location", "branch", "department"],
        CompletionTurnaround => ["type", "department", "month"],
        ReviewTurnaround => ["reviewer", "type"],
        _ => [],
    };
}

/// <summary>
/// The measures of the reports and their definitions (FR-HRM-TFA-56: indicators are configurable, explainable business measures; GPS presence and the number of task
/// events are never one). Every measure here is a count, a rate of counts or a time between two recorded moments; a test reads this list and refuses any measure that
/// counts events or positions.
/// </summary>
public static class TaskMeasures
{
    public sealed record Measure(string Code, string DefinitionKey);

    public static IReadOnlyList<Measure> All { get; } =
    [
        new("assigned", "hrm.task.measure.assigned"),
        new("completed", "hrm.task.measure.completed"),
        new("pending", "hrm.task.measure.pending"),
        new("overdue", "hrm.task.measure.overdue"),
        new("rejected", "hrm.task.measure.rejected"),
        new("returned", "hrm.task.measure.returned"),
        new("on_time_rate", "hrm.task.measure.on_time_rate"),
        new("rework_rate", "hrm.task.measure.rework_rate"),
        new("avg_turnaround_minutes", "hrm.task.measure.avg_turnaround_minutes"),
        new("avg_decision_minutes", "hrm.task.measure.avg_decision_minutes"),
        new("avg_rework_cycles", "hrm.task.measure.avg_rework_cycles"),
    ];

    /// <summary>A rate as an exact decimal fraction of four places (never a float), or null when nothing was counted.</summary>
    public static decimal? Rate(int part, int whole) => whole <= 0 ? null : Math.Round(part / (decimal)whole, 4, MidpointRounding.ToEven);

    /// <summary>Whole minutes between two moments, or null when either is missing or the order is wrong.</summary>
    public static int? Minutes(DateTimeOffset? from, DateTimeOffset? to) =>
        from is { } a && to is { } b && b >= a ? (int)Math.Min(int.MaxValue, Math.Floor((b - a).TotalMinutes)) : null;

    /// <summary>The average of whole minutes to one decimal place; null for nothing.</summary>
    public static decimal? Average(IReadOnlyCollection<int> minutes) =>
        minutes.Count == 0 ? null : Math.Round(minutes.Sum(m => (decimal)m) / minutes.Count, 1, MidpointRounding.ToEven);

    public static string Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
}

/// <summary>One thing about a task that others may see, and the permission that gates it (FR-HRM-TFA-68; R-1052). The page the employee sees is built from this table.</summary>
public sealed record TaskVisibilityItem(string Code, string LabelKey, string Gate, bool NeedsScope, IReadOnlyList<string> Parties);

/// <summary>
/// What a supervisor or reviewer can see of a task (FR-HRM-TFA-68), drawn from the same permission codes the services check, so the page cannot drift from the rules (a
/// test calls each gated endpoint without the permission). <c>Parties</c> are the relations that see the item: <c>assigner</c>, <c>reviewer</c> and <c>line_manager</c> by the
/// task's own record, <c>holders</c> for people who hold the gate permission with a data scope that covers the assignee.
/// </summary>
public static class TaskVisibilityRules
{
    public const string Assigner = "assigner";
    public const string Reviewer = "reviewer";
    public const string LineManager = "line_manager";
    public const string Holders = "holders";

    public static IReadOnlyList<TaskVisibilityItem> Items { get; } =
    [
        new("header", "hrm.task.visibility.header", "hrm.tasks.read", true, [Assigner, Reviewer, LineManager, Holders]),
        new("status_and_history", "hrm.task.visibility.status_and_history", "hrm.tasks.read", true, [Assigner, Reviewer, LineManager, Holders]),
        new("comments", "hrm.task.visibility.comments", "hrm.tasks.read", true, [Assigner, Reviewer, LineManager, Holders]),
        new("checkpoints", "hrm.task.visibility.checkpoints", "hrm.tasks.read", true, [Assigner, Reviewer, LineManager, Holders]),
        new("location_results", "hrm.task.visibility.location_results", "hrm.tasks.read", true, [Assigner, Reviewer, LineManager, Holders]),
        new("evidence", "hrm.task.visibility.evidence", "hrm.tasks.view_evidence", true, [Reviewer, Holders]),
        new("event_positions", "hrm.task.visibility.event_positions", "hrm.tasks.view_location", true, [Holders]),
        new("aggregated_map", "hrm.task.visibility.aggregated_map", "hrm.tasks.map", true, [Holders]),
        new("task_analytics", "hrm.task.visibility.task_analytics", "hrm.tasks.analytics_individual", true, [LineManager, Holders]),
    ];

    /// <summary>What nobody sees: the employee's own reviewers-only notes are never theirs to read, and no one sees a position in a list.</summary>
    public static IReadOnlyList<string> NeverShown { get; } = ["hrm.task.visibility.never_continuous", "hrm.task.visibility.never_in_lists"];
}
