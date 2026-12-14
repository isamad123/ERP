using Erp.Hrm.Application.Tasks;

namespace Erp.UnitTests.Tasks;

/// <summary>
/// Slice S1.67a Build item 3 (FR-HRM-TFA-15, -16, -17, -22): the shipped status-model file against the specification's transition table (spec 06a section 9A.2),
/// row by row. Every row is allowed for its actors; every other pair of status and action is refused; reasons and comments are asked where the table says.
/// </summary>
public sealed class TaskStateMachineTests
{
    private static readonly TaskStateMachine Model = TaskStateMachine.Load(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/task-status-model.json")));

    /// <summary>The specification's table: from (one row per from status), to, the actors, and what the row asks for (R = reason required, C = comment required).</summary>
    public static TheoryData<string, string, string, string, string> SpecTable => new()
    {
        { "draft", "assigned", "assign", "assigner", "" },
        { "draft", "closed", "cancel", "creator", "" },
        { "assigned", "acknowledged", "acknowledge", "assignee", "" },
        { "assigned", "on_hold", "hold", "assigner,manager", "R" },
        { "acknowledged", "on_hold", "hold", "assigner,manager", "R" },
        { "assigned", "closed", "cancel", "assigner,manager", "R" },
        { "acknowledged", "closed", "cancel", "assigner,manager", "R" },
        { "in_progress", "closed", "cancel", "assigner,manager", "R" },
        { "on_hold", "closed", "cancel", "assigner,manager", "R" },
        { "acknowledged", "in_progress", "start", "assignee", "" },
        { "in_progress", "on_hold", "hold", "assignee,manager", "R" },
        { "on_hold", "in_progress", "resume", "assignee,manager", "" },
        { "in_progress", "submitted", "submit", "assignee", "" },
        { "submitted", "completed", "approve", "reviewer", "" },
        { "submitted", "returned", "return", "reviewer", "C" },
        { "submitted", "rejected", "reject", "reviewer", "R" },
        { "returned", "in_progress", "rework", "assignee", "" },
        { "rejected", "closed", "close", "manager", "R" },
        { "completed", "closed", "close", "system,manager", "" },
        { "completed", "in_progress", "reopen", "manager", "R" },
    };

    [Fact]
    public void FR_HRM_TFA_15_the_model_has_the_ten_statuses_and_three_closure_reasons()
    {
        Assert.Equal(["draft", "assigned", "acknowledged", "in_progress", "on_hold", "submitted", "returned", "completed", "rejected", "closed"], Model.Statuses);
        Assert.Equal(["cancelled", "completed_archived", "rejected_closed"], Model.ClosureReasons);
        Assert.Equal(16, Model.Transitions.Count); // the sixteen rows of the specification's table
    }

    [Theory]
    [MemberData(nameof(SpecTable))]
    public void FR_HRM_TFA_16_every_row_of_the_table_is_allowed_for_its_actors_and_refused_for_the_others(string from, string to, string action, string actors, string asks)
    {
        var allowed = actors.Split(',');
        foreach (var actor in TaskActors.All)
        {
            var decision = Model.Decide(action, from, TaskActorRoles.Of(actor), "a reason", "a comment");
            if (allowed.Contains(actor))
            {
                Assert.True(decision.Allowed, $"{from} -{action}-> {to} by {actor}: {decision.Error}");
                Assert.Equal(to, decision.Transition!.To);
            }
            else
            {
                Assert.Equal(TaskStateMachine.ActorNotAllowed, decision.Error);
            }
        }

        var first = TaskActorRoles.Of(allowed[0]);
        var noReason = Model.Decide(action, from, first, null, "a comment");
        var noComment = Model.Decide(action, from, first, "a reason", "  ");
        Assert.Equal(asks == "R" ? TaskStateMachine.ReasonRequired : null, noReason.Error);
        Assert.Equal(asks == "C" ? TaskStateMachine.CommentRequired : null, noComment.Error);
    }

    [Fact]
    public void FR_HRM_TFA_16_every_pair_of_status_and_action_not_in_the_table_is_refused()
    {
        var table = SpecTable.Select(r => (r.Data.Item1, r.Data.Item3)).ToHashSet();
        var actions = Model.Transitions.Select(t => t.Action).Distinct().ToList();
        var everyone = new TaskActorRoles(TaskActors.All.ToHashSet(StringComparer.Ordinal));
        var refused = 0;
        foreach (var from in Model.Statuses)
        {
            foreach (var action in actions.Where(a => !table.Contains((from, a))))
            {
                Assert.Equal(TaskStateMachine.NotAllowedFromStatus, Model.Decide(action, from, everyone, "r", "c").Error);
                refused++;
            }

            // and no status moves to one the table does not name from it
            foreach (var to in Model.Statuses.Where(to => !SpecTable.Any(r => r.Data.Item1 == from && r.Data.Item2 == to)))
            {
                Assert.False(Model.Allows(from, to), $"{from} -> {to}");
            }
        }

        Assert.True(refused > 80);
        Assert.Equal(TaskStateMachine.Unknown, Model.Decide("approve_all", "submitted", everyone, null, null).Error);
    }

    [Fact]
    public void FR_HRM_TFA_15_a_closing_transition_records_its_closure_reason()
    {
        var manager = TaskActorRoles.Of(TaskActors.Manager);
        Assert.Equal("cancelled", Model.Decide("cancel", "in_progress", manager, "no longer needed", null).Transition!.Closure);
        Assert.Equal("rejected_closed", Model.Decide("close", "rejected", manager, "done", null).Transition!.Closure);
        Assert.Equal("completed_archived", Model.Decide("close", "completed", TaskActorRoles.Of(TaskActors.System), null, null).Transition!.Closure);
        Assert.Equal("cancelled", Model.Decide("cancel", "draft", TaskActorRoles.Of(TaskActors.Creator), null, null).Transition!.Closure);
        Assert.Null(Model.Decide("start", "acknowledged", TaskActorRoles.Of(TaskActors.Assignee), null, null).Transition!.Closure);
    }

    [Fact]
    public void FR_HRM_TFA_17_reasons_and_comments_are_bounded()
    {
        var long_ = new string('x', TaskStateMachine.MaxText + 1);
        Assert.Equal(TaskStateMachine.TextTooLong, Model.Decide("hold", "in_progress", TaskActorRoles.Of(TaskActors.Assignee), long_, null).Error);
    }

    [Fact]
    public void FR_HRM_TFA_22_overdue_is_worked_out_from_the_due_time_and_an_open_status_never_stored()
    {
        var now = new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero);
        Assert.True(Model.IsOverdue("in_progress", now.AddMinutes(-1), now));
        Assert.True(Model.IsOverdue("returned", now.AddDays(-2), now));
        Assert.False(Model.IsOverdue("in_progress", now.AddMinutes(1), now));
        Assert.False(Model.IsOverdue("submitted", now.AddDays(-1), now)); // waiting for the reviewer, not the assignee
        Assert.False(Model.IsOverdue("completed", now.AddDays(-1), now));
        Assert.False(Model.IsOverdue("draft", now.AddDays(-1), now));
        Assert.False(Model.IsOverdue("assigned", null, now));
        Assert.DoesNotContain("overdue", Model.Statuses);
    }

    [Fact]
    public void FR_HRM_TFA_16_a_broken_model_file_is_refused_when_loaded()
    {
        Assert.Throws<InvalidOperationException>(() => TaskStateMachine.Load("""{"statuses":["a","b"],"open":[],"closureReasons":[],"transitions":[{"action":"x","from":["a"],"to":"zz","actors":["assignee"]}]}"""));
        Assert.Throws<InvalidOperationException>(() => TaskStateMachine.Load("""{"statuses":["a","b"],"open":[],"closureReasons":[],"transitions":[{"action":"x","from":["a"],"to":"b","actors":["boss"]}]}"""));
        Assert.Throws<InvalidOperationException>(() => TaskStateMachine.Load("""{"statuses":["a","b"],"open":[],"closureReasons":[],"transitions":[{"action":"x","from":["a"],"to":"b","actors":["assignee"]},{"action":"x","from":["a"],"to":"b","actors":["assignee"]}]}"""));
        Assert.Throws<InvalidOperationException>(() => TaskStateMachine.Load("""{"statuses":["a","b"],"open":[],"closureReasons":[],"transitions":[{"action":"x","from":["a"],"to":"b","actors":["manager"]}]}"""));
    }

    internal static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
