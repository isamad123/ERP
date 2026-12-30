namespace Erp.Hrm.Application.Learning;

/// <summary>
/// Pure rules of learning (slice S1.50a; FR-HRM-LND-02, LND-03): who holds a seat, whether a seat is free, who is promoted from the waitlist, which
/// prerequisites are missing, whether a cost goes over the unit's budget, what a recorded outcome means for the enrolment and the record. No number is
/// built in: capacity, budget and prerequisites are the customer's data.
/// </summary>
public static class LearningRules
{
    public const string Required = "errors.hrm.learning.required";
    public const string FeedbackRating = "errors.hrm.learning.feedback_rating";
    public const string FeedbackNotOpen = "errors.hrm.learning.feedback_not_open";
    public const string OwnRecord = "errors.hrm.learning.own_record";
    public const string TextTooLong = "errors.hrm.learning.text_too_long";
    public const string CapacityInvalid = "errors.hrm.learning.capacity_invalid";
    public const string PeriodInvalid = "errors.hrm.learning.period_invalid";
    public const string OutcomeInvalid = "errors.hrm.learning.outcome_invalid";
    public const string PercentInvalid = "errors.hrm.learning.percent_invalid";
    public const string ScoreInvalid = "errors.hrm.learning.score_invalid";
    public const string HoursInvalid = "errors.hrm.learning.hours_invalid";
    public const string ExpiryInvalid = "errors.hrm.learning.expiry_invalid";
    public const string TooMany = "errors.hrm.learning.too_many";

    public const string CourseUnknown = "errors.hrm.learning.course_unknown";
    public const string SessionUnknown = "errors.hrm.learning.session_unknown";
    public const string NotPlanned = "errors.hrm.learning.not_planned";
    public const string NotOpen = "errors.hrm.learning.not_open";
    public const string AlreadyStarted = "errors.hrm.learning.already_started";
    public const string SessionEnded = "errors.hrm.learning.session_ended";
    public const string SessionNotHeld = "errors.hrm.learning.session_not_held";
    public const string SessionChangedAfterEnrolments = "errors.hrm.learning.course_locked";
    public const string CapacityBelowSeats = "errors.hrm.learning.capacity_below_seats";
    public const string AlreadyEnrolled = "errors.hrm.learning.already_enrolled";
    public const string PrerequisitesMissing = "errors.hrm.learning.prerequisites_missing";
    public const string EmploymentClosed = "errors.hrm.learning.employment_closed";
    public const string NotWithdrawable = "errors.hrm.learning.not_withdrawable";
    public const string UseWithdraw = "errors.hrm.learning.use_withdraw";
    public const string FileUnknown = "errors.hrm.learning.file_unknown";
    public const string ParticipantUnknown = "errors.hrm.learning.participant_unknown";
    public const string NoParticipants = "errors.hrm.learning.no_participants";
    public const string RecordUnknown = "errors.hrm.learning.record_unknown";
    public const string AlreadyCorrected = "errors.hrm.learning.already_corrected";
    public const string NotOnRoster = "errors.hrm.learning.not_on_roster";

    /// <summary>The outcomes a result can have (the values of <c>hrm.learning_records.outcome</c>).</summary>
    public static IReadOnlyList<string> Outcomes { get; } = ["passed", "failed", "completed", "attended", "no_show"];

    /// <summary>Enrolment statuses that hold a seat of the session (a person who came, or is coming).</summary>
    private static readonly string[] SeatHolders = ["enrolled", "attended", "completed", "failed", "no_show"];

    /// <summary>Enrolment statuses whose cost counts against the unit's budget: everything live, waiting or done (a withdrawn person costs nothing).</summary>
    private static readonly string[] CostHolders = ["nominated", "enrolled", "waitlisted", "attended", "completed", "failed", "no_show"];

    public static bool HoldsSeat(string status) => SeatHolders.Contains(status, StringComparer.Ordinal);

    public static bool CountsAgainstBudget(string status) => CostHolders.Contains(status, StringComparer.Ordinal);

    /// <summary>A seat is free when the session has no limit or fewer seat holders than its capacity.</summary>
    public static bool SeatFree(int? capacity, int taken) => capacity is null || taken < capacity.Value;

    /// <summary>Seats left, or null for no limit.</summary>
    public static int? SeatsLeft(int? capacity, int taken) => capacity is null ? null : Math.Max(0, capacity.Value - taken);

    /// <summary>Whether a participant may say what they thought of a session: they had a seat, did not miss it, and it is over (its end has passed or its results are recorded; G34, B164).</summary>
    public static bool FeedbackOpen(string enrolmentStatus, string sessionStatus, DateTimeOffset endAt, DateTimeOffset now) =>
        enrolmentStatus is "attended" or "completed" or "failed" || (enrolmentStatus == "enrolled" && (sessionStatus == "completed" || (sessionStatus is "open" or "in_progress" && endAt <= now)));

    /// <summary>The field errors of a feedback (empty when it is valid).</summary>
    public static Dictionary<string, string[]> CheckFeedback(int? rating, string? comment)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (rating is not (>= 1 and <= 5))
        {
            errors["rating"] = [rating is null ? Required : FeedbackRating];
        }

        if ((comment?.Trim().Length ?? 0) > 2000)
        {
            errors["comment"] = [TextTooLong];
        }

        return errors;
    }

    /// <summary>The waitlist in promotion order: the earliest to join first (the id breaks a tie, so the order is the same in every run).</summary>
    public static IReadOnlyList<WaitingPerson> PromotionOrder(IEnumerable<WaitingPerson> waiting) =>
        [.. waiting.OrderBy(w => w.QueuedAt).ThenBy(w => w.Id)];

    /// <summary>The prerequisite codes not yet passed or completed by the person (comparison ignores case).</summary>
    public static IReadOnlyList<string> MissingPrerequisites(IEnumerable<string>? required, IEnumerable<string> doneCourseCodes)
    {
        var done = doneCourseCodes.Select(c => c.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        return [.. (required ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Where(c => !done.Contains(c.ToLowerInvariant())).OrderBy(c => c, StringComparer.Ordinal)];
    }

    /// <summary>True when the cost would take the unit's committed cost past its budget; a budget of zero (or none) is no budget check (Q3).</summary>
    public static bool OverBudget(decimal budget, decimal committed, decimal cost) => budget > 0m && cost > 0m && committed + cost > budget;

    /// <summary>The enrolment status a recorded outcome gives.</summary>
    public static string StatusOf(string outcome) => outcome switch
    {
        "passed" or "completed" => "completed",
        "failed" => "failed",
        "no_show" => "no_show",
        _ => "attended",
    };

    /// <summary>Whether the outcome earns a completed-learning entry: a person who did not come has none (the roster shows it; the record is for learning done).</summary>
    public static bool EarnsRecord(string outcome) => outcome != "no_show";

    /// <summary>
    /// The expiry a passed or completed course that awards a certification gives when the result names none: the completion date plus the months of validity the course
    /// states (S1.50b, LND-05). A course without a stated validity, or an outcome that earned nothing, gives none; the months are the customer's data.
    /// </summary>
    public static DateOnly? DefaultExpiry(DateOnly completedOn, string? awardsCertification, int? validMonths, string outcome) =>
        !string.IsNullOrWhiteSpace(awardsCertification) && validMonths is > 0 && outcome is "passed" or "completed" ? completedOn.AddMonths(validMonths.Value) : null;

    /// <summary>The field errors of one participant's result (empty when it is valid).</summary>
    public static Dictionary<string, string[]> CheckResult(string? outcome, decimal? attendancePct, decimal? score, decimal? hours = null)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (outcome is null || !Outcomes.Contains(outcome, StringComparer.Ordinal))
        {
            errors["outcome"] = [outcome is null ? Required : OutcomeInvalid];
        }

        if (attendancePct is < 0m or > 1m)
        {
            errors["attendancePct"] = [PercentInvalid];
        }

        if (score is < 0m)
        {
            errors["score"] = [ScoreInvalid];
        }

        if (hours is < 0m)
        {
            errors["hours"] = [HoursInvalid];
        }

        return errors;
    }

    /// <summary>The year of a session's start in the company's time zone is the budget period; the caller passes the company's date.</summary>
    public static (DateOnly From, DateOnly To) BudgetYear(DateOnly sessionDay) => (new DateOnly(sessionDay.Year, 1, 1), new DateOnly(sessionDay.Year, 12, 31));
}

/// <summary>A person on the waitlist of a session.</summary>
public sealed record WaitingPerson(Guid Id, DateTimeOffset QueuedAt);
