using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Checklists;

namespace Erp.Hrm.Application.Learning;

/// <summary>
/// Pure rules of mandatory training and certifications (slice S1.50b; FR-HRM-LND-04, LND-05). Due dates, rounds, status, certification state and the compliance
/// summary are worked out here from dates and counts. Every number (days to complete, months of validity, reminder lead times) is the customer's data
/// (rule, course, setting); none is built in.
/// </summary>
public static class TrainingRules
{
    public const string Required = "errors.hrm.training.required";
    public const string RuleInvalid = "errors.hrm.training.rule_invalid";
    public const string DueDaysInvalid = "errors.hrm.training.due_days_invalid";
    public const string RecurrenceInvalid = "errors.hrm.training.recurrence_invalid";
    public const string CourseUnknown = "errors.hrm.training.course_unknown";
    public const string RuleUnknown = "errors.hrm.training.rule_unknown";
    public const string RequirementUnknown = "errors.hrm.training.requirement_unknown";
    public const string RuleNotActive = "errors.hrm.training.rule_not_active";
    public const string AlreadyClosed = "errors.hrm.training.already_closed";
    public const string ReasonRequired = "errors.hrm.training.reason_required";
    public const string OwnRequirement = "errors.hrm.training.own_requirement";
    public const string StartsInvalid = "errors.hrm.training.starts_invalid";
    public const string RangeInvalid = "errors.hrm.training.range_invalid";

    /// <summary>The most days a rule may give to complete a course (a sanity limit on typing, ten years).</summary>
    public const int MostDueDays = 3650;

    /// <summary>The longest repeat period of a rule in months.</summary>
    public const int MostRecurrenceMonths = 240;

    /// <summary>The anchor of a requirement: a new joiner counts from the joining date, a person already employed from the rule's start, whichever is later.</summary>
    public static DateOnly Anchor(DateOnly joinedOn, DateOnly ruleStart) => joinedOn > ruleStart ? joinedOn : ruleStart;

    /// <summary>The due date: the anchor plus the days the rule allows.</summary>
    public static DateOnly DueDate(DateOnly anchor, int dueWithinDays) => anchor.AddDays(dueWithinDays);

    /// <summary>
    /// The anchor of the next round after a completion: the completion date. The next due date is the completion plus the rule's repeat months; a rule
    /// without a repeat period follows the certification the course awarded (its expiry date), and without either there is no next round.
    /// </summary>
    public static DateOnly? NextDue(DateOnly completedOn, int? recurrenceMonths, DateOnly? certificateExpiresOn) =>
        recurrenceMonths is > 0 ? completedOn.AddMonths(recurrenceMonths.Value) : certificateExpiresOn is { } e && e > completedOn ? e : null;

    /// <summary>An open requirement is due until its due date has passed, then overdue (the due date itself is still due).</summary>
    public static string OpenStatus(DateOnly due, DateOnly today) => due < today ? "overdue" : "due";

    public static bool IsOpen(string status) => status is "due" or "overdue";

    /// <summary>
    /// The rounds of a person and a rule, the newest first (G34, B165). A round follows another by its beginning, not by its due date: a renewal may be due before the first round was. Two rounds that begin on the same day
    /// (whoever finished on the day the rule started) stand in the order of their life: the one that is not completed follows the completed one.
    /// </summary>
    public static IOrderedEnumerable<T> NewestFirst<T>(IEnumerable<T> rounds, Func<T, DateOnly?> anchor, Func<T, string> status, Func<T, DateOnly> due) =>
        rounds.OrderByDescending(r => anchor(r) ?? DateOnly.MinValue).ThenBy(r => status(r) == "completed").ThenByDescending(due);

    /// <summary>
    /// Where a person stands with a rule today (G34, B165), from the statuses of the rounds, the newest first: the newest round counts, whatever came before it. Open and not yet due after a completed one is
    /// <see cref="RenewalAhead"/>: still trained.
    /// </summary>
    public static string StandOf(IReadOnlyList<string> newestFirst)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        return newestFirst[0] == "due" && newestFirst.Skip(1).Contains("completed", StringComparer.Ordinal) ? RenewalAhead : newestFirst[0];
    }

    /// <summary>Trained today, with the next round begun and not due yet.</summary>
    public const string RenewalAhead = "renewal_ahead";

    /// <summary>The reminder stage of a requirement on a day: before:N, due or overdue, or null while none has begun (the same stages as checklist items).</summary>
    public static string? StageOn(DateOnly due, DateOnly today, IEnumerable<int> leads) => ChecklistRules.StageOn(due, today, leads);

    public static bool IsNewStage(string? stage, string? lastSent, IEnumerable<int> leads) => ChecklistRules.IsNew(stage, lastSent, leads);

    public static IReadOnlyList<int> Leads(IEnumerable<string> values) => ChecklistRules.Leads(values);

    /// <summary>The state of a certification on a day: valid, expiring (within the largest reminder lead) or expired (its expiry date has passed).</summary>
    public static string CertificationState(DateOnly expiresOn, DateOnly today, int expiringWithinDays) =>
        expiresOn < today ? "expired" : expiresOn <= today.AddDays(expiringWithinDays) ? "expiring" : "valid";

    /// <summary>The reminder stage a certification is in on a day (before:N or due; an expired one is stage "expired").</summary>
    public static string? CertificationStageOn(DateOnly expiresOn, DateOnly today, IEnumerable<int> leads)
    {
        if (expiresOn < today)
        {
            return "expired";
        }

        string? current = null;
        foreach (var (stage, before) in ChecklistRules.Stages(leads).Where(s => s.Stage != "overdue"))
        {
            if (today >= expiresOn.AddDays(-before))
            {
                current = stage;
            }
        }

        return current;
    }

    /// <summary>The stage order of certification reminders (the same as <see cref="CertificationStageOn"/> walks).</summary>
    public static IReadOnlyList<string> CertificationStages(IEnumerable<int> leads) =>
        [.. ChecklistRules.Stages(leads).Where(s => s.Stage != "overdue").Select(s => s.Stage), "expired"];

    /// <summary>True when the stage is later than every stage already sent for this certification (a late-found certification gets the nearest stage only).</summary>
    public static bool IsNewCertificationStage(string? stage, IEnumerable<string> sent, IEnumerable<int> leads)
    {
        if (stage is null)
        {
            return false;
        }

        var order = CertificationStages(leads).ToList();
        var now = order.IndexOf(stage);
        return now >= 0 && sent.All(s => order.IndexOf(s) < now);
    }

    /// <summary>The share of requirements met, as an exact fraction in text (completed over those that count: completed plus open); null when nothing counts. Waived ones do not count.</summary>
    public static string? CompliancePct(int completed, int open)
    {
        var counted = completed + open;
        return counted == 0 ? null : Math.Round(completed * 100m / counted, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>The field errors of a rule (empty when valid). <paramref name="ruleProblem"/> is the problem the rule language reported, if any.</summary>
    public static Dictionary<string, string[]> CheckRule(JsonElement? appliesRule, string? ruleProblem, int? dueWithinDays, int? recurrenceMonths, DateOnly? startsOn)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (appliesRule is null)
        {
            errors["appliesRule"] = [Required];
        }
        else if (ruleProblem is not null)
        {
            errors["appliesRule"] = [ruleProblem];
        }

        if (dueWithinDays is null)
        {
            errors["dueWithinDays"] = [Required];
        }
        else if (dueWithinDays is < 0 or > MostDueDays)
        {
            errors["dueWithinDays"] = [DueDaysInvalid];
        }

        if (recurrenceMonths is < 1 or > MostRecurrenceMonths)
        {
            errors["recurrenceMonths"] = [RecurrenceInvalid];
        }

        if (startsOn is { } s && s.Year < 2000)
        {
            errors["startsOn"] = [StartsInvalid];
        }

        return errors;
    }
}
