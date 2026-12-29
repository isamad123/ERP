using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>One line of a stored result as the set-up checks read it.</summary>
public sealed record SetupLine(Guid ComponentId, string Code, string Kind, decimal Amount, DateOnly? PeriodStart);

/// <summary>
/// The pure rules that say when a pay set-up cannot be right (slice G6, CR-233; FR-HRM-PAY-01, -02, -05, -07, -11). They read an employee's frozen snapshot and stored lines only, so a check sees exactly what the
/// calculation saw, and they never work out or change an amount: each answers whether the validation of the run has something to say. No statutory value is here; the words of a tax rule and the tables of a scheme are
/// the customer's.
/// </summary>
public static class PaySetupChecks
{
    /// <summary>The kinds of pay part that change what somebody receives; an informational line or an employer contribution pays and deducts nothing.</summary>
    private static readonly string[] Paying = ["earning", "reimbursement", "deduction"];

    /// <summary>The quantities whose reading makes unpaid leave count: a part that follows the days or hours somebody worked or was paid for leaves the day out by itself.</summary>
    private static readonly string[] FollowsDays = [PayInputNames.UnpaidLeaveDays, PayInputNames.PaidDays, PayInputNames.WorkedDays, PayInputNames.WorkedHours];

    /// <summary>The same for an unpaid absent day (R-3491): days paid still hold it, days and hours worked do not.</summary>
    private static readonly string[] FollowsWork = [PayInputNames.WorkedDays, PayInputNames.WorkedHours];

    private static readonly string[] FollowsHours = [PayInputNames.WorkedHours];

    /// <summary>
    /// A7 (R-3281): the quantities of the month that no part of the salary reads, as flags in display order. A name counts as read when an earning, reimbursement or deduction of the salary in force on the last paid day
    /// names it in its formula, itself or through a part it is built on. Unpaid leave and unpaid absence also count when the largest standing earning follows the days (R-3491, R-3495): a small part that does so
    /// says nothing about a basic salary paid in full. Without any standing earning (piece work only) nothing is said about them (R-3495a). Only an employee paid the period in full has such quantities.
    /// </summary>
    public static IReadOnlyList<string> UnreadQuantities(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.InputsOnly || SalaryDay(snapshot) is not { } day)
        {
            return []; // without any salary the employee is not calculated at all, which says more
        }

        var salary = SalaryOf(snapshot, day);
        var read = new Lazy<HashSet<string>>(() => ReadBy(salary));
        bool Unread(string given, params string[] names) => Given(snapshot, given) > 0m && !names.Any(read.Value.Contains);
        var standing = new Lazy<Dictionary<Guid, decimal>>(() => Standing(snapshot, day, salary));
        bool? Follows(string[] names, bool byDay) => LargestFollows(salary, standing.Value, names, byDay);

        var flags = new List<string>();
        // Hours paid by the hour hold the overtime hours at the plain rate: only an extra rate is missing then, and there is one when the weighted hours are more than the hours.
        if ((Unread(PayInputNames.OvertimeHours, PayInputNames.OvertimeHours, PayInputNames.OvertimeMinutes)
             && !(Given(snapshot, PayInputNames.OvertimeHours) * 60m <= Given(snapshot, PayInputNames.OvertimeMinutes) + 0.5m && Follows(FollowsHours, byDay: false) == true))
            // Overtime added to a locked month comes as a difference of that month when the salary reads overtime (S1.39a); a salary that reads none pays none.
            || Unread(PayInputNames.AdjustmentOvertimeMinutes, PayInputNames.AdjustmentOvertimeMinutes, PayInputNames.OvertimeHours, PayInputNames.OvertimeMinutes))
        {
            flags.Add(PayFlags.OvertimeNotPaid);
        }

        if (Unread(PayInputNames.LateDeductions, PayInputNames.LateDeductions, PayInputNames.LateDeductionMinutes))
        {
            flags.Add(PayFlags.LatenessNotDeducted);
        }

        if ((Unread(PayInputNames.UnpaidLeaveHours, PayInputNames.UnpaidLeaveHours) && Follows(FollowsHours, byDay: false) == false)
            || (Unread(PayInputNames.UnpaidLeaveDays, PayInputNames.UnpaidLeaveDays) && Follows(FollowsDays, byDay: true) == false))
        {
            flags.Add(PayFlags.UnpaidLeaveNotDeducted);
        }

        if (Unread(PayInputNames.UnpaidAbsentDays, PayInputNames.UnpaidAbsentDays) && Follows(FollowsWork, byDay: false) == false)
        {
            flags.Add(PayFlags.AbsenceNotDeducted);
        }

        if (Unread(PayInputNames.LeaveEncashmentDays, PayInputNames.LeaveEncashmentDays) || Unread(PayInputNames.LeaveEncashmentHours, PayInputNames.LeaveEncashmentHours))
        {
            flags.Add(PayFlags.LeavePayoutNotPaid);
        }

        return flags;
    }

    /// <summary>
    /// R-3281, R-3491: whether a paying part of the salary reads the unpaid absent days. Only then is there a deduction for somebody to approve; a salary by the days or hours worked never paid the day.
    /// </summary>
    public static bool DeductsAbsence(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SalaryDay(snapshot) is { } day && ReadBy(SalaryOf(snapshot, day)).Contains(PayInputNames.UnpaidAbsentDays);
    }

    /// <summary>
    /// B120 (R-3285, FR-HRM-PAY-05, -07), the opposite of <see cref="UnreadQuantities"/>: whether unpaid leave of the month was taken twice. A deduction that took an amount reads the days (or hours) of unpaid leave, and a pay
    /// part it is worked out from already gets smaller with them, by its pro-rata rule, its method or its own formula. A deduction built on a part that is paid in full is right. One that names no pay part (a fixed amount
    /// for a day) is only named when every earning of the month already got smaller, because it may stand for a part paid in full.
    /// </summary>
    public static bool TakesLeaveTwice(PaySnapshot snapshot, IEnumerable<SetupLine> lines)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(lines);
        if (snapshot.InputsOnly || SalaryDay(snapshot) is not { } day)
        {
            return false;
        }

        var salary = SalaryOf(snapshot, day);
        var paid = lines.Where(l => l.Amount != 0m && l.PeriodStart is null).Select(l => l.ComponentId).ToHashSet();
        return Twice(PayInputNames.UnpaidLeaveDays, FollowsDays, byDay: true) || Twice(PayInputNames.UnpaidLeaveHours, [PayInputNames.UnpaidLeaveHours, PayInputNames.WorkedHours], byDay: false);

        bool Twice(string quantity, string[] follows, bool byDay)
        {
            if (Given(snapshot, quantity) <= 0m)
            {
                return false;
            }

            bool Smaller((SnapshotComponent Component, SnapshotVersion Version) part) =>
                (byDay && part.Version.ProRataRule is not ("none" or null)) || OwnNames(part.Version).Inputs.Any(follows.Contains);
            foreach (var deduction in salary.Where(c => c.Component.Kind == "deduction" && !c.Version.IsStatutory && paid.Contains(c.Component.ComponentId)))
            {
                var (bases, read) = Under(salary, deduction);
                if (!read.Contains(quantity))
                {
                    continue;
                }

                if (bases.Count > 0 ? bases.Any(Smaller) : salary.Where(c => c.Component.Kind == "earning" && paid.Contains(c.Component.ComponentId)).ToList() is { Count: > 0 } all && all.TrueForAll(Smaller))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// A9 (R-3282): whether the employee's salary holds an income tax part payroll works out (<c>statutory</c> and <c>income_tax</c>). An employee without any salary answers yes: there is nothing to look at.
    /// </summary>
    public static bool HasIncomeTax(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SalaryDay(snapshot) is not { } day || SalaryOf(snapshot, day).Any(c => c.Version.IsStatutory && c.Version.Flags.GetValueOrDefault(TaxCalculation.IncomeTaxFlag));
    }

    /// <summary>What the tax calculator froze for the employee, or null when it froze nothing (no income tax part in the company).</summary>
    public static TaxFrozen? TaxOf(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Statutory.TryGetValue(TaxCalculation.IncomeTaxFlag, out var frozen) && frozen.ValueKind == JsonValueKind.Object ? frozen.Deserialize<TaxFrozen>(PaySnapshotCodec.Options) : null;
    }

    /// <summary>
    /// A9 (R-3282): the earnings of the month that the tax rule has no word for, by code. A part says something about tax when its version carries a word of the rule's base, switched on or, on purpose, off
    /// (<c>"taxable": false</c>), or a kind of payment the rule treats as exempt. A reimbursement is no income, and arrears speak for the part's own month.
    /// </summary>
    public static IReadOnlyList<string> WithoutTaxWord(PaySnapshot snapshot, TaxRule rule, IEnumerable<SetupLine> lines)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(lines);
        var words = TaxWords(rule).ToHashSet(StringComparer.Ordinal);
        var exempt = (rule.Irregular?.Kinds ?? []).Where(k => k.Treatment == TaxIrregular.Exempt).Select(k => k.Kind).ToHashSet(StringComparer.Ordinal);
        var last = LastDay(snapshot);
        return [.. lines.Where(l => l.Kind == "earning" && l.Amount != 0m && l.PeriodStart is null).DistinctBy(l => l.ComponentId)
            .Where(l => snapshot.Components.FirstOrDefault(c => c.ComponentId == l.ComponentId)?.Versions.LastOrDefault(v => v.ValidFrom <= last) is { } version
                        && !version.Flags.Keys.Any(words.Contains) && !(version.TaxTreatment is { } kind && exempt.Contains(kind)))
            .Select(l => l.Code).Order(StringComparer.Ordinal)];
    }

    /// <summary>The words of a rule's base: added, taken off or left out.</summary>
    public static IReadOnlyList<string> TaxWords(TaxRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return [.. rule.Include.Concat(rule.Subtract).Concat(rule.Exclude).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A8 (R-3283): whether a contribution of the employee was worked out from an amount table, as its base or its ceiling. Those amounts are per month; in a pay group with another frequency the contribution is not
    /// right, and how a month is divided is for the payroll and tax professional. A scheme that goes by rate only, and a person who is not registered or exempt, are fine in every frequency. An early salary run
    /// is asked for the parts of the salary, because its projected contributions are not among its lines.
    /// </summary>
    public static bool UsesMonthlyAmount(PaySnapshot snapshot, IEnumerable<SetupLine> lines)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(lines);
        if (!snapshot.Statutory.TryGetValue(ContributionCalculation.ContributionFlag, out var json) || json.ValueKind != JsonValueKind.Object || json.Deserialize<ContributionFrozen>(PaySnapshotCodec.Options) is not { } frozen)
        {
            return false;
        }

        var monthly = frozen.Schemes.Where(s => s.Registration == ContributionFrozenScheme.Applicable && s.Scheme is { } x && (x.Base.Method == ContributionSchemePolicy.Table || x.Ceiling.Method == ContributionSchemePolicy.Table))
            .SelectMany(s => s.Scheme!.Components()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return monthly.Count > 0 && (snapshot.Scope == PayMemberScopes.EarlySalary && SalaryDay(snapshot) is { } day
            ? SalaryOf(snapshot, day).Any(c => c.Version.IsStatutory && monthly.Contains(c.Component.Code))
            : lines.Any(l => l.Amount != 0m && monthly.Contains(l.Code)));
    }

    /// <summary>
    /// B30 (R-3285): whether the salary leaves out days the employee was employed in the pay group, before its first day, between two salaries or after its end. Without any salary the employee is not calculated, which
    /// says more. Only an employee paid the period in full is asked.
    /// </summary>
    public static bool HasDaysWithoutSalary(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.InputsOnly || SalaryDay(snapshot) is null)
        {
            return false;
        }

        foreach (var range in snapshot.Employment.Employed)
        {
            var next = range.From;
            foreach (var salary in snapshot.Compensation.OrderBy(c => c.ValidFrom))
            {
                if (salary.ValidFrom <= next && (salary.ValidTo is null || salary.ValidTo > next))
                {
                    next = salary.ValidTo ?? range.To.AddDays(1);
                }
            }

            if (next <= range.To)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// R-3493: whether days of the employment in the period lie in no pay group at all: no run pays them. Days in another pay group are that group's.
    /// </summary>
    public static bool HasDaysWithoutPayGroup(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.InputsOnly)
        {
            return false;
        }

        var (run, person) = (snapshot.Run, snapshot.Employment);
        var next = person.JoiningDate > run.PeriodStart ? person.JoiningDate : run.PeriodStart;
        var last = person.SeparationDate is { } left && left < run.PeriodEnd ? left : run.PeriodEnd;
        foreach (var a in snapshot.Assignments.Where(a => a.PayGroupId is not null).OrderBy(a => a.ValidFrom))
        {
            if (a.ValidFrom <= next && (a.ValidTo is null || a.ValidTo > next))
            {
                next = a.ValidTo ?? last.AddDays(1);
            }
        }

        return next <= last;
    }

    /// <summary>The structure of the salary in force on the employee's last paid day in the period; null without a salary or for a run that pays only its own inputs.</summary>
    public static Guid? StructureOf(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.InputsOnly || SalaryDay(snapshot) is not { } day ? null : snapshot.Compensation.FirstOrDefault(c => c.ValidFrom <= day && (c.ValidTo is null || c.ValidTo > day))?.StructureId;
    }

    /// <summary>
    /// B37 (R-3285): whether a structure with this rule is meant for the employee. A rule by grade is asked for the grade on the last paid day, one by kind of employee for the kind of the employment; the rule "individual", no
    /// rule and one that cannot be read say nothing against anybody.
    /// </summary>
    public static bool MeantFor(PaySnapshot snapshot, JsonElement? rule)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var (grades, types, error) = ComponentRules.CheckAssignRule(rule);
        if (error is not null || SalaryDay(snapshot) is not { } day)
        {
            return true;
        }

        var grade = snapshot.Assignments.LastOrDefault(a => a.ValidFrom <= day && (a.ValidTo is null || a.ValidTo > day))?.GradeId;
        return (grades.Count == 0 || (grade is { } g && grades.Contains(g))) && (types.Count == 0 || types.Contains(snapshot.Employment.EmployeeType, StringComparer.Ordinal));
    }

    /// <summary>A quantity of the month, counted on the days the employee is employed in the pay group.</summary>
    private static decimal Given(PaySnapshot s, string name) =>
        s.Inputs.Where(i => i.Name == name && i.Value is not null && (i.Date is not { } on || s.Employment.Employed.Any(r => r.From <= on && r.To >= on))).Sum(i => i.Value!.Value);

    /// <summary>
    /// Whether the largest standing earning of the salary gets smaller by itself with the days or hours named, by its method, its formula, a part it is built on or (<paramref name="byDay"/>) its pro-rata rule; null
    /// when the salary has no standing earning (R-3495, R-3495a). A part worked out by law says nothing.
    /// </summary>
    private static bool? LargestFollows(List<(SnapshotComponent Component, SnapshotVersion Version)> salary, Dictionary<Guid, decimal> standing, string[] names, bool byDay)
    {
        var (following, full) = (0m, 0m);
        foreach (var part in salary.Where(c => c.Component.Kind == "earning" && !c.Version.IsStatutory))
        {
            var amount = standing.GetValueOrDefault(part.Component.ComponentId);
            if ((byDay && part.Version.ProRataRule is not ("none" or null)) || names.Any(ReadBy(salary, part).Contains))
            {
                following = Math.Max(following, amount);
            }
            else
            {
                full = Math.Max(full, amount);
            }
        }

        return following <= 0m && full <= 0m ? null : following >= full;
    }

    /// <summary>
    /// R-3495a: what each part of the salary of the day gives by itself in a whole month that was worked in full, asked of the engine. What belongs to this month only is left out: amounts typed in (piece work, a
    /// commission, a bonus), overtime, lateness, leave paid out and arrears, and also the days away, so neither a good month nor a long leave decides which part is the main pay.
    /// </summary>
    private static Dictionary<Guid, decimal> Standing(PaySnapshot s, DateOnly day, List<(SnapshotComponent Component, SnapshotVersion Version)> salary)
    {
        // Only to compare the size of an hourly pay with a monthly one when nobody worked an hour this month; no amount is ever paid from it.
        const decimal usualHours = 8m;
        bool InForce(DateOnly from, DateOnly? to) => from <= day && (to is null || to > day);
        var start = s.Run.PeriodStart;
        var days = s.Run.PeriodEnd.DayNumber - start.DayNumber + 1 - s.Days.NonWorking.Distinct().Count(d => d >= start && d <= s.Run.PeriodEnd);
        var (worked, hours) = (Given(s, PayInputNames.WorkedDays), Given(s, PayInputNames.WorkedHours));
        PayInputItem Named(string name, decimal value) => new(s.Employment.EmploymentId, "standing", "standing", null, name, value);
        var month = s with
        {
            EngineVersion = PayEngine.Version,
            RecoveryCapPercent = null,
            Employment = s.Employment with { Employed = [new DateRange(start, s.Run.PeriodEnd)] },
            Days = new SnapshotDays(true, s.Days.NonWorking),
            Compensation = [.. s.Compensation.Where(c => InForce(c.ValidFrom, c.ValidTo)).Select(c => c with { ValidFrom = start, ValidTo = null })],
            StructureRows = [.. s.StructureRows.Where(r => InForce(r.ValidFrom, r.ValidTo)).Select(r => r with { ValidFrom = start, ValidTo = null }).Where(r => salary.Any(c => c.Component.ComponentId == r.ComponentId && !c.Version.IsStatutory))],
            Components = [.. salary.Where(c => !c.Version.IsStatutory).Select(c => c.Component with { Versions = [c.Version with { ValidFrom = start, ValidTo = null }] })],
            Inputs =
            [
                .. s.Inputs.Where(i => i.Name is not (null or PayInputNames.WorkedDays or PayInputNames.WorkedHours)).Select(i => i.Name!).Distinct(StringComparer.Ordinal).Select(n => Named(n, 0m)),
                Named(PayInputNames.WorkedDays, days),
                Named(PayInputNames.WorkedHours, days * (worked > 0m && hours > 0m ? hours / worked : usualHours)),
            ],
            Statutory = new Dictionary<string, JsonElement>(),
        };
        return PayEngine.Calculate(month, []).Lines.GroupBy(l => l.ComponentId).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
    }

    /// <summary>What a version reads by itself: the quantities it counts or names, and the codes of the pay parts in its formula.</summary>
    private static (IReadOnlyCollection<string> Inputs, IReadOnlyCollection<string> Components) OwnNames(SnapshotVersion version) => version.Method switch
    {
        "per_day" => ([PayInputNames.PaidDays], []),
        "per_hour" => ([PayInputNames.WorkedHours], []),
        "attendance_linked" => ([PayInputNames.WorkedDays], []),
        "formula" when FormulaLanguage.Parse(version.Formula).Tree is { } tree && FormulaLanguage.Names(tree) is var (components, inputs) => ([.. inputs], [.. components]),
        _ => ([], []),
    };

    /// <summary>What a part is worked out from: the earnings it names and the quantities it reads, itself or through a line that is no earning (a total or a helper line, for example).</summary>
    private static (List<(SnapshotComponent Component, SnapshotVersion Version)> Earnings, HashSet<string> Read) Under(List<(SnapshotComponent Component, SnapshotVersion Version)> salary, (SnapshotComponent Component, SnapshotVersion Version) part)
    {
        var found = new List<(SnapshotComponent, SnapshotVersion)>();
        var read = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Guid> { part.Component.ComponentId };
        var waiting = new Queue<(SnapshotComponent Component, SnapshotVersion Version)>([part]);
        while (waiting.TryDequeue(out var one))
        {
            var (inputs, codes) = OwnNames(one.Version);
            read.UnionWith(inputs);
            foreach (var next in salary.Where(c => (codes.Contains(c.Component.Code) || (one.Version.Method == "percent_of" && one.Version.Bases.Contains(c.Component.ComponentId))) && seen.Add(c.Component.ComponentId)))
            {
                if (next.Component.Kind == "earning")
                {
                    found.Add(next);
                }
                else
                {
                    waiting.Enqueue(next);
                }
            }
        }

        return (found, read);
    }

    /// <summary>The last day of the period the employee is employed in the pay group (the period's last day when none is).</summary>
    private static DateOnly LastDay(PaySnapshot s) => s.Employment.Employed.Count == 0 ? s.Run.PeriodEnd : s.Employment.Employed.Max(r => r.To);

    /// <summary>The last employed day with a salary, the day whose salary the engine takes for parts that are not pro-rated; null without any.</summary>
    private static DateOnly? SalaryDay(PaySnapshot s)
    {
        var last = LastDay(s);
        return s.Compensation.Where(c => c.ValidFrom <= last).Select(c => (DateOnly?)(c.ValidTo is { } to && to <= last ? to.AddDays(-1) : last)).Max();
    }

    /// <summary>The parts of the salary in force on the day, each with its version of that day.</summary>
    private static List<(SnapshotComponent Component, SnapshotVersion Version)> SalaryOf(PaySnapshot s, DateOnly day)
    {
        bool InForce(DateOnly from, DateOnly? to) => from <= day && (to is null || to > day);
        var structures = s.Compensation.Where(c => InForce(c.ValidFrom, c.ValidTo)).Select(c => c.StructureId).ToHashSet();
        var ids = s.StructureRows.Where(r => structures.Contains(r.StructureId) && InForce(r.ValidFrom, r.ValidTo)).Select(r => r.ComponentId).ToHashSet();
        return [.. s.Components.Where(c => ids.Contains(c.ComponentId))
            .Select(c => (Component: c, Version: c.Versions.FirstOrDefault(v => InForce(v.ValidFrom, v.ValidTo)))).Where(c => c.Version is not null).Select(c => (c.Component, c.Version!))];
    }

    /// <summary>The named quantities that reach a paying part of the salary, or only the one given: named in its formula, counted by its method, or read by a part it is built on.</summary>
    private static HashSet<string> ReadBy(List<(SnapshotComponent Component, SnapshotVersion Version)> salary, (SnapshotComponent Component, SnapshotVersion Version)? only = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        var waiting = new Queue<(SnapshotComponent Component, SnapshotVersion Version)>(only is { } one ? [one] : salary.Where(c => !c.Version.IsStatutory && Paying.Contains(c.Component.Kind, StringComparer.Ordinal)));
        while (waiting.TryDequeue(out var part))
        {
            if (!seen.Add(part.Component.ComponentId))
            {
                continue;
            }

            switch (part.Version.Method)
            {
                case "per_day":
                    names.Add(PayInputNames.PaidDays);
                    break;
                case "per_hour":
                    names.Add(PayInputNames.WorkedHours);
                    break;
                case "attendance_linked":
                    names.Add(PayInputNames.WorkedDays);
                    break;
                case "percent_of":
                    foreach (var based in salary.Where(c => part.Version.Bases.Contains(c.Component.ComponentId)))
                    {
                        waiting.Enqueue(based);
                    }

                    break;
                case "formula" when FormulaLanguage.Parse(part.Version.Formula).Tree is { } tree:
                    var (components, inputs) = FormulaLanguage.Names(tree);
                    names.UnionWith(inputs);
                    foreach (var based in salary.Where(c => components.Contains(c.Component.Code)))
                    {
                        waiting.Enqueue(based);
                    }

                    break;
            }
        }

        return names;
    }
}
