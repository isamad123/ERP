using System.Text.Json;

namespace Erp.Hrm.Application.Tasks;

/// <summary>The ten statuses of a task (FR-HRM-TFA-15).</summary>
public static class TaskStatuses
{
    public const string Draft = "draft";
    public const string Assigned = "assigned";
    public const string Acknowledged = "acknowledged";
    public const string InProgress = "in_progress";
    public const string OnHold = "on_hold";
    public const string Submitted = "submitted";
    public const string Returned = "returned";
    public const string Completed = "completed";
    public const string Rejected = "rejected";
    public const string Closed = "closed";
}

/// <summary>Who may make a transition (the status model's actors).</summary>
public static class TaskActors
{
    public const string Creator = "creator";
    public const string Assigner = "assigner";
    public const string Assignee = "assignee";
    public const string Manager = "manager";
    public const string Reviewer = "reviewer";
    public const string System = "system";

    public static IReadOnlyList<string> All { get; } = [Creator, Assigner, Assignee, Manager, Reviewer, System];
}

/// <summary>The actions of the status model (the API's verbs).</summary>
public static class TaskActions
{
    public const string Assign = "assign";
    public const string Cancel = "cancel";
    public const string Acknowledge = "acknowledge";
    public const string Hold = "hold";
    public const string Start = "start";
    public const string Resume = "resume";
    public const string Submit = "submit";
    public const string Approve = "approve";
    public const string Return = "return";
    public const string Reject = "reject";
    public const string Rework = "rework";
    public const string Close = "close";
    public const string Reopen = "reopen";
}

/// <summary>Whether a reason or a comment is asked for: <c>none</c>, <c>optional</c> or <c>required</c>.</summary>
public static class TaskTextRule
{
    public const string None = "none";
    public const string Optional = "optional";
    public const string Required = "required";
}

/// <summary>One row of the status model: an action from some statuses to one status, its actors and what it asks for.</summary>
public sealed record TaskTransition(
    string Action,
    IReadOnlyList<string> From,
    string To,
    IReadOnlyList<string> Actors,
    string? Permission,
    string Reason,
    string Comment,
    string? Closure,
    string? Condition);

/// <summary>What the caller is to a task, worked out by the service: the roles it may act in.</summary>
public sealed record TaskActorRoles(IReadOnlySet<string> Roles)
{
    public bool Has(string role) => Roles.Contains(role);

    public static TaskActorRoles Of(params string[] roles) => new(roles.ToHashSet(StringComparer.Ordinal));
}

/// <summary>The state machine's answer: the transition to make, or the refusal key.</summary>
public sealed record TaskTransitionDecision(TaskTransition? Transition, string? Error)
{
    public bool Allowed => Transition is not null;
}

/// <summary>
/// The one status model of field tasks (slice S1.67a finding 2, R-991; FR-HRM-TFA-15 to -17, -22): loaded from the status-model file
/// (<c>Access/task-status-model.json</c>), it allows exactly the table's transitions for the table's actors and refuses every other move; reasons and comments
/// are required where the table says. Pure: the service works out the caller's roles, conditions and locks.
/// </summary>
public sealed class TaskStateMachine
{
    public const string Unknown = "errors.hrm.task.transition_unknown";
    public const string NotAllowedFromStatus = "errors.hrm.task.transition_not_allowed";
    public const string ActorNotAllowed = "errors.hrm.task.actor_not_allowed";
    public const string ReasonRequired = "errors.hrm.task.reason_required";
    public const string CommentRequired = "errors.hrm.task.comment_required";
    public const string TextTooLong = "errors.hrm.task.text_too_long";
    public const int MaxText = 2000;

    private TaskStateMachine(IReadOnlyList<string> statuses, IReadOnlyList<string> open, IReadOnlyList<string> closures, IReadOnlyList<TaskTransition> transitions)
    {
        Statuses = statuses;
        Open = open;
        ClosureReasons = closures;
        Transitions = transitions;
    }

    public IReadOnlyList<string> Statuses { get; }

    /// <summary>Statuses in which the assignee still owes work: the ones overdue is worked out for.</summary>
    public IReadOnlyList<string> Open { get; }

    public IReadOnlyList<string> ClosureReasons { get; }

    public IReadOnlyList<TaskTransition> Transitions { get; }

    /// <summary>Reads and checks the status-model file: every status, actor and closure named exists, and no two rows leave one status by the same action.</summary>
    public static TaskStateMachine Load(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var statuses = Texts(root, "statuses");
        var open = Texts(root, "open");
        var closures = Texts(root, "closureReasons");
        var transitions = new List<TaskTransition>();
        foreach (var t in root.GetProperty("transitions").EnumerateArray())
        {
            var transition = new TaskTransition(
                t.GetProperty("action").GetString()!,
                Texts(t, "from"),
                t.GetProperty("to").GetString()!,
                Texts(t, "actors"),
                Optional(t, "permission"),
                Optional(t, "reason") ?? TaskTextRule.None,
                Optional(t, "comment") ?? TaskTextRule.None,
                Optional(t, "closure"),
                Optional(t, "condition"));
            Check(transition, statuses, closures);
            transitions.Add(transition);
        }

        var clash = transitions.SelectMany(t => t.From.Select(f => (f, t.Action))).GroupBy(x => x).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
        {
            throw new InvalidOperationException($"task status model: action {clash.Key.Action} leaves {clash.Key.f} twice");
        }

        if (open.Except(statuses).Any())
        {
            throw new InvalidOperationException("task status model: an open status is not a status");
        }

        return new TaskStateMachine(statuses, open, closures, transitions);
    }

    /// <summary>
    /// The same model tightened (FR-KRN-MET-30): the given (action, from) pairs are removed, and a reason or comment is required on the others named.
    /// A transition from several statuses is split so only the named status changes.
    /// </summary>
    public TaskStateMachine Adjusted(IReadOnlyCollection<(string Action, string From)> removed, IReadOnlyCollection<(string Action, string From)> reason,
        IReadOnlyCollection<(string Action, string From)> comment)
    {
        var transitions = Transitions.SelectMany(t => t.From.Where(f => !removed.Contains((t.Action, f))).Select(f => t with
        {
            From = [f],
            Reason = reason.Contains((t.Action, f)) ? TaskTextRule.Required : t.Reason,
            Comment = comment.Contains((t.Action, f)) ? TaskTextRule.Required : t.Comment,
        })).ToList();
        return new TaskStateMachine(Statuses, Open, ClosureReasons, transitions);
    }

    /// <summary>The transition the action makes from the status, or null when the table has none.</summary>
    public TaskTransition? Find(string action, string from) =>
        Transitions.FirstOrDefault(t => t.Action == action && t.From.Contains(from, StringComparer.Ordinal));

    /// <summary>True when the table has a transition from one status to the other (any action).</summary>
    public bool Allows(string from, string to) => Transitions.Any(t => t.To == to && t.From.Contains(from, StringComparer.Ordinal));

    /// <summary>
    /// Decides a requested action: the table must have it from the current status, one of the caller's roles must be among its actors, and a required reason or
    /// comment must be given (TFA-16, -17). Texts are at most <see cref="MaxText"/> characters.
    /// </summary>
    public TaskTransitionDecision Decide(string action, string from, TaskActorRoles roles, string? reason, string? comment)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (!Transitions.Any(t => t.Action == action))
        {
            return new(null, Unknown);
        }

        var transition = Find(action, from);
        if (transition is null)
        {
            return new(null, NotAllowedFromStatus);
        }

        if (!transition.Actors.Any(roles.Has))
        {
            return new(null, ActorNotAllowed);
        }

        if (reason is { Length: > MaxText } || comment is { Length: > MaxText })
        {
            return new(null, TextTooLong);
        }

        if (transition.Reason == TaskTextRule.Required && string.IsNullOrWhiteSpace(reason))
        {
            return new(null, ReasonRequired);
        }

        if (transition.Comment == TaskTextRule.Required && string.IsNullOrWhiteSpace(comment))
        {
            return new(null, CommentRequired);
        }

        return new(transition, null);
    }

    /// <summary>Overdue is never stored (TFA-22): a task is overdue while it is open and its due time has passed.</summary>
    public bool IsOverdue(string status, DateTimeOffset? dueAt, DateTimeOffset now) =>
        dueAt is { } due && due < now && Open.Contains(status, StringComparer.Ordinal);

    private static void Check(TaskTransition t, IReadOnlyList<string> statuses, IReadOnlyList<string> closures)
    {
        if (t.From.Count == 0 || t.From.Concat([t.To]).Any(s => !statuses.Contains(s, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException($"task status model: {t.Action} names an unknown status");
        }

        if (t.Actors.Count == 0 || t.Actors.Any(a => !TaskActors.All.Contains(a, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException($"task status model: {t.Action} names an unknown actor");
        }

        if ((t.To == TaskStatuses.Closed) != (t.Closure is not null) || (t.Closure is not null && !closures.Contains(t.Closure, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException($"task status model: {t.Action} to {t.To} needs exactly a known closure reason when it closes");
        }

        string[] rules = [TaskTextRule.None, TaskTextRule.Optional, TaskTextRule.Required];
        if (!rules.Contains(t.Reason) || !rules.Contains(t.Comment))
        {
            throw new InvalidOperationException($"task status model: {t.Action} has an unknown reason or comment rule");
        }

        if (t.Actors.Contains(TaskActors.Manager) && t.Permission is null)
        {
            throw new InvalidOperationException($"task status model: {t.Action} by a manager names no permission");
        }
    }

    private static List<string> Texts(JsonElement e, string name) => [.. e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];

    private static string? Optional(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
