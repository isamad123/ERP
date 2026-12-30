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

    /// <summary>A round has opened: one event per person who takes part and per line manager, also for somebody added to an open round (G34, R-3868).</summary>
    public const string RoundOpened = "hrm.review.opened";

    /// <summary>A review of a named kind (self, manager, skip level) can be answered: one event per person, round and run of the daily job (G34).</summary>
    public const string ReviewWaiting = "hrm.review.waiting";

    /// <summary>The deadline of such a review is near (setting <c>hrm.prf.reminder_days</c>) and it is not sent yet (G34).</summary>
    public const string ReviewReminder = "hrm.review.reminder";

    /// <summary>The same two for feedback about a colleague (peer, 360). Private notices: nobody but the person can tell that they were asked, or that they have not answered (G34, R-3867, R-3556).</summary>
    public const string FeedbackWaiting = "hrm.review.feedback_waiting";

    public const string FeedbackReminder = "hrm.review.feedback_reminder";

    /// <summary>The job that raises phase reminders and the notices of reviews.</summary>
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

/// <summary>Permissions, events and the document type of slice S1.73c (calibration, talent grid, feedback, check-ins, improvement plans; FR-HRM-PRF-05 to PRF-08).</summary>
public static class TalentPermissions
{
    /// <summary>Read the distribution and the adjustments of a cycle, and enter the cycle's guideline and 9-box rules (HR).</summary>
    public const string Calibrate = "hrm.calibration_adjustments.manage";

    /// <summary>Read the 9-box grid and place people on it by hand (HR). In no masked baseline role.</summary>
    public const string Grid = "hrm.talent_placements.manage";

    /// <summary>Give feedback, recognition and check-in notes to a colleague, and keep one's own one-on-ones.</summary>
    public const string Feedback = "hrm.feedback_entries.give";

    /// <summary>Read the feedback visible to a line manager or to HR for a person inside the data scope of the grant.</summary>
    public const string FeedbackTeam = "hrm.feedback_entries.read_team";

    /// <summary>Plan and keep one-on-ones with a direct report, and answer the ones planned with oneself (employee, line manager).</summary>
    public const string CheckIns = "hrm.check_ins.use";

    /// <summary>Draft a plan, add items and record their results for people inside the data scope of the grant (line manager, HR).</summary>
    public const string PlansManage = "hrm.improvement_plans.manage";

    /// <summary>HR oversight: activate a plan, record its outcome, cancel it and read every plan (HR).</summary>
    public const string PlansOversee = "hrm.improvement_plans.oversee";

    /// <summary>Read the plans one is the subject of.</summary>
    public const string PlansReadOwn = "hrm.improvement_plans.read_own";

    public static IReadOnlyList<string> HandWritten { get; } = [Calibrate, Grid, Feedback, FeedbackTeam, CheckIns, PlansManage, PlansOversee, PlansReadOwn];
}

/// <summary>Names of calibration and plan events and the approval document type (S1.73c).</summary>
public static class TalentEvents
{
    public const string CalibrationDocumentType = "hrm.calibration";

    /// <summary>Raised when an adjustment is decided; carries ids only (no rating).</summary>
    public const string CalibrationDecided = "hrm.calibration.decided";

    /// <summary>The consumer that gives the rating in force to raises nobody has recommended yet (G34, B162).</summary>
    public const string IncrementRatingsConsumer = "hrm.increment_ratings";

    public const string PlanActivated = "hrm.improvement_plan.activated";
}

/// <summary>Permissions and events of slice S1.73d (headcount plans and succession; FR-HRM-WFP-01, WFP-02).</summary>
public static class PlanningPermissions
{
    public const string PlansManage = "hrm.headcount_plans.manage";

    public const string PlansApprove = "hrm.headcount_plans.approve";

    public const string SuccessionRead = "hrm.succession_candidates.read";

    public const string SuccessionManage = "hrm.succession_candidates.manage";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [PlansManage, PlansApprove, SuccessionRead, SuccessionManage];
}

/// <summary>Names of the events of S1.73d.</summary>
public static class PlanningEvents
{
    public const string PlanApproved = "hrm.headcount_plan.approved";

    public const string ReadinessList = "hrm.succession_readiness";
}
