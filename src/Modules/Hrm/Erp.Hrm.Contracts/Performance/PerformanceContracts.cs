namespace Erp.Hrm.Contracts.Performance;

/// <summary>
/// Permissions of performance (slice S1.49a, CR-104; FR-HRM-PRF-01, PRF-02, GHR-02, GHR-09, FR-XM-32). Cycles, participants, goals and goal updates are written only by
/// the performance service (generated writes closed); reads are the generated <c>&lt;table&gt;.read</c> codes. Who may be written for is the data scope of the grant:
/// an employee manages their own goals, a line manager the direct team's, HR everyone's.
/// </summary>
public static class PerformancePermissions
{
    /// <summary>Make, change, open, advance and close a review cycle, and generate its participants (HR).</summary>
    public const string ManageCycles = "hrm.review_cycles.manage";

    /// <summary>Add a person to a cycle, or leave one out, with a reason (HR).</summary>
    public const string ManageParticipants = "hrm.review_participants.manage";

    /// <summary>Make, change, cascade, submit and cancel goals inside the data scope of the grant.</summary>
    public const string ManageGoals = "hrm.goals.manage";

    /// <summary>Record a progress update on a goal inside the data scope of the grant.</summary>
    public const string RecordProgress = "hrm.goal_updates.record";

    public const string ReadCycles = "hrm.review_cycles.read";

    public const string ReadParticipants = "hrm.review_participants.read";

    public const string ReadGoals = "hrm.goals.read";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [ManageCycles, ManageParticipants, ManageGoals, RecordProgress];
}

/// <summary>Events, owner types, document types and job codes of performance (slice S1.49a).</summary>
public static class PerformanceEvents
{
    /// <summary>Approval route of a goal (a new goal, or a new version of an approved goal).</summary>
    public const string GoalDocumentType = "hrm.goal";

    public const string CycleAggregateType = "hrm.review_cycle";

    /// <summary>Owner type of the evidence files of a goal's progress: the owner id is the goal (<c>IAttachmentOwner</c>, CR-114).</summary>
    public const string OwnerType = "hrm.goals";

    /// <summary>A phase deadline of a cycle has come: one event per person who has something to do (once per phase).</summary>
    public const string PhaseDue = "hrm.review.phase_due";

    /// <summary>The job that raises phase reminders.</summary>
    public const string PhaseJob = "hrm.review_phase_reminders";
}

/// <summary>The status values of <c>hrm.review_cycles</c>, <c>hrm.review_participants</c> and <c>hrm.goals</c> the performance service uses.</summary>
public static class PerformanceStatus
{
    public const string Draft = "draft";
    public const string GoalSetting = "goal_setting";
    public const string InProgress = "in_progress";
    public const string Reviewing = "reviewing";
    public const string Closed = "closed";

    public const string NotStarted = "not_started";
    public const string GoalsSet = "goals_set";
    public const string Excluded = "excluded";

    public const string GoalAgreed = "agreed";
    public const string GoalInProgress = "in_progress";
    public const string GoalCancelled = "cancelled";
}
