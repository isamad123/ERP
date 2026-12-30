using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;

namespace Erp.Hrm.Application.Attendance;

/// <summary>What a version of a field journey assignment names (CR-199 Part A, R-1915): employees, an S1.23 rule or a unit.</summary>
public static class FieldJourneyTargets
{
    public const string Employees = "employees";
    public const string Rule = "rule";
    public const string Unit = "unit";

    public static IReadOnlyList<string> All { get; } = [Employees, Rule, Unit];
}

/// <summary>
/// A version of an assignment as the rules read it: whom it names, the days it is in force (<paramref name="To"/> is the day after the last one), and the two people who made it so.
/// <paramref name="Rule"/> is the rule of a rule or unit version (a unit is the condition "unit equals", with or without its sub-units); null for named employees. <paramref name="Members"/> are the
/// named employees, or who a rule or unit version named when one person alone made it (X1, R-3335).
/// </summary>
public sealed record FieldJourneyVersion(Guid Id, PolicyRule? Rule, IReadOnlySet<Guid> Members, DateOnly From, DateOnly? To, bool Withdrawn, Guid Maker, Guid? Approver);

/// <summary>What a new version does to an earlier one of its series: nothing, an earlier end, or a withdrawal because it had not started (R-1916).</summary>
public enum FieldJourneyEffect
{
    None,
    End,
    Withdraw,
}

/// <summary>
/// The pure rules of field journey assignments (slice S1.81a, CR-199 Part A; R-1915 to R-1918): dates, who is covered on a day, and when a second person is needed.
/// </summary>
public static class FieldJourneyRules
{
    /// <summary>The most employees one version names one by one (an input limit; a larger group is a rule or a unit).</summary>
    public const int MaxMembers = 500;
    public const int MaxNote = 2000;

    public const string TargetInvalid = "errors.hrm.field_journey.target";
    public const string RuleEmpty = "errors.hrm.field_journey.rule_empty";
    public const string EmployeeUnknown = "errors.hrm.field_journey.employee_unknown";
    public const string TooManyEmployees = "errors.hrm.field_journey.too_many_employees";
    public const string UnitUnknown = "errors.hrm.field_journey.unit_unknown";
    public const string TooEarly = "errors.hrm.field_journey.too_early";
    public const string ToBeforeFrom = "errors.hrm.field_journey.to_before_from";
    public const string NoteTooLong = "errors.hrm.field_journey.note_too_long";
    public const string Nobody = "errors.hrm.field_journey.nobody";
    public const string Own = "errors.hrm.field_journey.own";
    public const string OwnApproval = "errors.hrm.field_journey.own_approval";
    public const string Ended = "errors.hrm.field_journey.ended";
    public const string TooLate = "errors.hrm.field_journey.approval_too_late";
    public const string EmploymentRequired = "errors.hrm.field_journey.employment_required";

    /// <summary>The dates of a first version, a change or an end (R-1916): from tomorrow on, because a journey shows whole days and a day already begun was not assigned.</summary>
    public static IReadOnlyDictionary<string, string[]> Dates(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (from is not { } start || start <= today)
        {
            errors["validFrom"] = [TooEarly];
        }
        else if (to is { } end && end <= start)
        {
            errors["validTo"] = [ToBeforeFrom];
        }

        return errors;
    }

    /// <summary>A second person approves when more people than the company's number are covered; while the number is not set (0) every assignment waits (R-1918).</summary>
    public static bool NeedsSecondPerson(int people, int above) => above <= 0 || people > above;

    /// <summary>The first day after an approval given on <paramref name="today"/>: the day asked for, or tomorrow when that day has come (R-1918).</summary>
    public static DateOnly StartAfterApproval(DateOnly asked, DateOnly today) => asked > today ? asked : today.AddDays(1);

    /// <summary>What happens to an earlier version of a series when the series changes or ends on <paramref name="day"/>.</summary>
    public static FieldJourneyEffect EffectOn(DateOnly from, DateOnly? to, bool withdrawn, DateOnly day) =>
        withdrawn || (to is { } end && end <= day) ? FieldJourneyEffect.None : from >= day ? FieldJourneyEffect.Withdraw : FieldJourneyEffect.End;

    public static bool InForce(FieldJourneyVersion version, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(version);
        return !version.Withdrawn && version.From <= day && (version.To is not { } to || to > day);
    }

    /// <summary>
    /// Whether a version in force covers a person that day: named, or matched by the rule on the person's own details of that day. Never its maker or approver, whatever the rule
    /// says (nobody assigns themselves, R-1917); a person without job details that day matches no rule.
    /// </summary>
    public static bool Covers(FieldJourneyVersion version, PolicyAttributes who, Guid? user, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> subtrees)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(who);
        return !MadeBy(version, user) && Names(version, who, subtrees);
    }

    /// <summary>Whether the version's words name the person, its maker included (the check that refuses an assignment of oneself).</summary>
    public static bool Names(FieldJourneyVersion version, PolicyAttributes who, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> subtrees)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(who);
        return version.Rule is null ? version.Members.Contains(who.EmploymentId) : who.HasAssignment && PolicyRules.Evaluate(version.Rule, who, subtrees).Met;
    }

    /// <summary>
    /// Whether the version goes on taking in people without a second person having read that it does: a rule or a unit one person made alone (X1, R-3335). <see cref="FieldJourneyVersion.Members"/> are
    /// then the people counted when it was made; the others wait while its maker has assigned more people than one person may.
    /// </summary>
    public static bool MadeAlone(FieldJourneyVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Rule is not null && version.Approver is null;
    }

    /// <summary>A unit as a rule of the policy framework, so one evaluation serves rules and units.</summary>
    public static PolicyRule UnitRule(Guid unitId, bool subUnits) =>
        new([new PolicyCondition(PolicyRules.Unit, null, PolicyRules.EqualsOp, [JsonSerializer.SerializeToElement(unitId)], subUnits)]);

    /// <summary>
    /// What a recorded day changes for a person against the day recorded before it, by the versions that cover them: true started, false ended, null another version; and whether there is
    /// anything to tell (R-1998).
    /// </summary>
    public static (bool Tell, bool? Started) Turn(IReadOnlySet<Guid> before, IReadOnlySet<Guid> now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(now);
        return before.SetEquals(now) ? (false, null) : (true, before.Count == 0 ? true : now.Count == 0 ? false : null);
    }

    /// <summary>Whether the user made or approved the version. An employee without a user made nothing, also when the version had no approver.</summary>
    public static bool MadeBy(FieldJourneyVersion version, Guid? user)
    {
        ArgumentNullException.ThrowIfNull(version);
        return user is { } u && (u == version.Maker || u == version.Approver);
    }
}
