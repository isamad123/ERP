using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The validation flags of a run's employees (slice S1.38a Build items 1 and 2; FR-HRM-PAY-11, BR-10), kept in <c>hrm.pay_run_employees.validation_flags</c>.
/// A blocking flag stops validation until the data is fixed and the employee recalculated, or the employee is excluded (or held, S1.39); a warning never
/// stops it and may be accepted with a reason (an override, <see cref="PayRunPermissions.FlagsAccept"/>), which is stored next to it as
/// <c>accepted:&lt;flag&gt;</c>. <see cref="NotEligible"/> (S1.35b) and <see cref="Excluded"/> mark an excluded employee and are not validation flags.
/// S1.54b (CR-126): an <b>approval</b> flag (<see cref="Approvals"/>: the month's deduction for unpaid absent days) stops validation like a blocking one until a person with
/// its own permission approves it (stored like an acceptance, <c>accepted:absent_deduction</c>); a recalculation of the employee asks for it again. The deduction limit and
/// the minimum-wage check raise a warning or, when the company's setting says so, a blocking flag of their own.
/// </summary>
public static class PayFlags
{
    public const string NegativeNet = "negative_net";
    public const string MissingBank = "missing_bank";
    public const string MissingTaxId = "missing_tax_id";
    public const string MissingStatutoryId = "missing_statutory_id";

    /// <summary>A contribution scheme applies to the employee (registration) but a component its shares go to is not in their pay (S1.37a review finding 1).</summary>
    public const string ContributionComponentMissing = "contribution_component_missing";

    /// <summary>The employee's pay holds a contribution scheme's component but they have no registration row of the scheme (a zero line; S1.37a review finding 1).</summary>
    public const string ContributionNotRegistered = "contribution_not_registered";
    public const string VarianceAboveThreshold = "variance_above_threshold";
    public const string Duplicate = "duplicate";
    public const string NoAttendance = "no_attendance";

    /// <summary>A pending retroactive adjustment of the employee is left out of this run: it cannot pay it or it was deferred from it (S1.39b, CR-112 S1.39a detail m); it waits.</summary>
    public const string RetroWaiting = "retro_waiting";
    public const string Incomplete = "incomplete";

    /// <summary>S1.54b G1: the employee's pay holds unpaid absent days; the payroll officer approves the deduction each month (never automatic).</summary>
    public const string AbsentDeduction = "absent_deduction";

    /// <summary>S1.54b G8: the employee's counted deductions are above the company's limit in percent of gross earnings (warning: setting <c>warn</c>).</summary>
    public const string DeductionAboveLimit = "deduction_above_limit";

    /// <summary>S1.54b G8: the same, when the company's setting says <c>block</c>.</summary>
    public const string DeductionAboveLimitBlocking = "deduction_above_limit_blocking";

    /// <summary>S1.54b G9: the employee's wage is below the minimum wage of their work location's region in the company's table (warning: setting <c>warn</c>).</summary>
    public const string BelowMinimumWage = "below_minimum_wage";

    /// <summary>S1.54b G9: the same, when the company's setting says <c>block</c>.</summary>
    public const string BelowMinimumWageBlocking = "below_minimum_wage_blocking";

    /// <summary>S1.54b G9: the check is on but the minimum of the employee's region cannot be read (no table in force, no row for the region, no work location).</summary>
    public const string MinimumWageUnknown = "minimum_wage_unknown";

    /// <summary>S1.82a (R-2171): an early payment in another currency is still open; this run cannot take it off.</summary>
    public const string EarlyOtherCurrency = "early_other_currency";

    /// <summary>S1.82a (R-2172): an early payment of an earlier month is left out because that month is not final yet; its own run takes it off first.</summary>
    public const string EarlyMonthOpen = "early_month_open";

    /// <summary>S1.92 (R-2353): the person has moved to another company and this run leaves a part of an early payment open; no later run takes it off, so HR collects it by hand.</summary>
    public const string EarlyAfterMove = "early_after_move";

    /// <summary>S1.87 (R-2547): payroll locked an earlier month without this employee, although their employment, pay group and salary covered it; nothing pays it by itself (R-2421).</summary>
    public const string LockedMonthUnpaid = "locked_month_unpaid";

    /// <summary>R-3612: a one-time input of the employee, or the cancellation of one, waits for a payroll manager; the run is not locked before it is decided.</summary>
    public const string InputWaiting = "input_waiting";

    /// <summary>G6 A7 (R-3281): approved overtime of the month that no part of the salary reads, so it is not paid; in a salary by the hour only when the overtime carries an extra rate (R-3491).</summary>
    public const string OvertimeNotPaid = "overtime_not_paid";

    /// <summary>G6 A7: a deduction for lateness or leaving early that no part of the salary reads, so it is not taken.</summary>
    public const string LatenessNotDeducted = "lateness_not_deducted";

    /// <summary>G6 A7: unpaid leave that no part of the salary reads while its largest standing earning does not follow the days or hours either (R-3495, R-3495a), so it is paid.</summary>
    public const string UnpaidLeaveNotDeducted = "unpaid_leave_not_deducted";

    /// <summary>G6 A7: unpaid absent days that no part of the salary reads while its largest standing earning does not follow the days or hours worked either, so they are paid. It takes the place of <see cref="AbsentDeduction"/>: nothing is deducted, so there is nothing to approve.</summary>
    public const string AbsenceNotDeducted = "absence_not_deducted";

    /// <summary>G6 A7: leave paid out in the month that no part of the salary reads, so the money is not paid.</summary>
    public const string LeavePayoutNotPaid = "leave_payout_not_paid";

    /// <summary>G6 A9 (R-3282): a tax rule applies to the person and their salary holds no income tax part, so no tax is taken.</summary>
    public const string TaxComponentMissing = "tax_component_missing";

    /// <summary>G6 A9: an earning of the month for which the person's tax rule knows no word and nobody said no on purpose (the parts are kept beside the flag, <see cref="TaxWordParts"/>).</summary>
    public const string TaxWordMissing = "tax_word_missing";

    /// <summary>
    /// G6 A8 (R-3283): a contribution worked out from a monthly amount in a pay group that is not paid monthly; blocking: nobody has said how a month is divided, so the amount is wrong in every period.
    /// </summary>
    public const string MonthlyAmountUndivided = "monthly_amount_undivided";

    /// <summary>G6 B30 (R-3285): the salary covers only a part of the days the person was employed in the run's pay group, so the other days are paid nothing.</summary>
    public const string DaysWithoutSalary = "days_without_salary";

    /// <summary>G6 (R-3493): the person was employed on days of the month that lie in no pay group, so no run pays those days.</summary>
    public const string DaysWithoutPayGroup = "days_without_pay_group";

    /// <summary>G6 B37 (R-3285): the salary structure names the grades or kinds of employee it is for, and the person is none of them.</summary>
    public const string StructureNotForPerson = "structure_not_for_person";

    /// <summary>G6 B120 (R-3285): unpaid leave makes a pay part smaller and a deduction takes the same days off that part once more.</summary>
    public const string LeaveTakenTwice = "leave_taken_twice";

    /// <summary>
    /// G6 B27 (R-3284): somebody is employed and in no pay group. Never on a run's row, because the person is in no run: the flags list names them beside it.
    /// </summary>
    public const string NotInPayGroup = "not_in_pay_group";

    /// <summary>S1.75b (R-2064): the period's approved rate is another than the one the employee was calculated with; blocking: recalculate with a fresh snapshot.</summary>
    public const string ExchangeRateChanged = "exchange_rate_changed";

    /// <summary>An employee the run excluded because they left its eligibility after a calculation (S1.35b).</summary>
    public const string NotEligible = "not_eligible";

    /// <summary>An employee a person excluded from the run with a reason (S1.38a Build item 2).</summary>
    public const string Excluded = "excluded";

    /// <summary>The prefix of an accepted warning: <c>accepted:variance_above_threshold</c>.</summary>
    public const string AcceptedPrefix = "accepted:";

    /// <summary>
    /// The prefix that keeps a month behind <see cref="LockedMonthUnpaid"/> beside the flag (<c>locked_month:&lt;id of the month's locked run&gt;</c>; review S1.87 M1): an acceptance is given for exactly the
    /// months the validation named, so another month of the same person is asked again.
    /// </summary>
    private const string LockedMonthPrefix = "locked_month:";

    /// <summary>The prefix that keeps a pay part behind <see cref="TaxWordMissing"/> beside the flag (<c>tax_word:&lt;code of the part&gt;</c>, G6): an acceptance covers the parts it named, as with the months.</summary>
    private const string TaxWordPrefix = "tax_word:";

    /// <summary>What is kept beside a flag to say what it is about: the flag and the prefix of its details.</summary>
    private static readonly (string Flag, string Prefix)[] Details = [(LockedMonthUnpaid, LockedMonthPrefix), (TaxWordMissing, TaxWordPrefix)];

    /// <summary>Blocking flags, in display order: never accepted (BR-10 for a negative net).</summary>
    public static IReadOnlyList<string> Blocking { get; } = [NegativeNet, Incomplete, MissingBank, Duplicate, DeductionAboveLimitBlocking, BelowMinimumWageBlocking, ExchangeRateChanged, MonthlyAmountUndivided];

    /// <summary>Approvals (S1.54b): they stop validation until approved by a person with the flag's own permission (<see cref="ApprovalPermission"/>).</summary>
    public static IReadOnlyList<string> Approvals { get; } = [AbsentDeduction];

    /// <summary>Warnings, in display order: each may be accepted with a reason.</summary>
    public static IReadOnlyList<string> Warnings { get; } =
        [VarianceAboveThreshold, NoAttendance, MissingTaxId, MissingStatutoryId, ContributionComponentMissing, ContributionNotRegistered, RetroWaiting, DeductionAboveLimit, BelowMinimumWage, MinimumWageUnknown, EarlyOtherCurrency, EarlyMonthOpen, EarlyAfterMove, LockedMonthUnpaid,
            OvertimeNotPaid, LatenessNotDeducted, UnpaidLeaveNotDeducted, AbsenceNotDeducted, LeavePayoutNotPaid, TaxComponentMissing, TaxWordMissing, DaysWithoutSalary, DaysWithoutPayGroup, StructureNotForPerson, LeaveTakenTwice, InputWaiting];

    /// <summary>Every validation flag, blocking first, then approvals, then warnings.</summary>
    public static IReadOnlyList<string> All { get; } = [.. Blocking, .. Approvals, .. Warnings];

    public static bool IsBlocking(string flag) => Blocking.Contains(flag, StringComparer.Ordinal);

    public static bool IsWarning(string flag) => Warnings.Contains(flag, StringComparer.Ordinal);

    public static bool IsApproval(string flag) => Approvals.Contains(flag, StringComparer.Ordinal);

    /// <summary>
    /// Whether two runs of a month pay one person different claims through the same component (G8, re-check N4): everything either run took for it comes from claims (<paramref name="claimSources"/>), and no claim is in
    /// both. Then nothing is paid twice. The same claim in both, or an amount entered by hand in either, stays a possible duplicate.
    /// </summary>
    public static bool DifferentClaims(IReadOnlyCollection<(string Source, Guid? Id)> mine, IReadOnlyCollection<(string Source, Guid? Id)> theirs, IReadOnlyCollection<string> claimSources) =>
        mine.Count > 0 && theirs.Count > 0 && mine.Concat(theirs).All(i => i.Id is not null && claimSources.Contains(i.Source)) && !mine.Intersect(theirs).Any();

    /// <summary>Whether an open flag stops validation, the review and the lock: a blocking flag, or an approval not yet given (S1.54b).</summary>
    public static bool Stops(string flag) => IsBlocking(flag) || IsApproval(flag);

    /// <summary>The permission that approves an approval flag (S1.54b); null for any other flag (a warning is accepted with <see cref="PayRunPermissions.FlagsAccept"/>).</summary>
    public static string? ApprovalPermission(string flag) => flag == AbsentDeduction ? PayRunPermissions.AbsentDeductionApprove : null;

    /// <summary>The validation flags an employee carries (accepted or not), in display order.</summary>
    public static IReadOnlyList<string> Raised(IEnumerable<string> stored) =>
        [.. All.Where(f => (stored ?? []).Contains(f, StringComparer.Ordinal))];

    /// <summary>The flags not accepted: blocking ones always, warnings and approvals without their <c>accepted:</c> marker.</summary>
    public static IReadOnlyList<string> Open(IEnumerable<string> stored)
    {
        var list = (stored ?? []).ToList();
        return [.. Raised(list).Where(f => IsBlocking(f) || !list.Contains(AcceptedPrefix + f, StringComparer.Ordinal))];
    }

    /// <summary>The approvals given (S1.54b).</summary>
    public static IReadOnlyList<string> ApprovedOf(IEnumerable<string> stored)
    {
        var list = (stored ?? []).ToList();
        return [.. Approvals.Where(f => list.Contains(f, StringComparer.Ordinal) && list.Contains(AcceptedPrefix + f, StringComparer.Ordinal))];
    }

    /// <summary>The warnings accepted.</summary>
    public static IReadOnlyList<string> AcceptedOf(IEnumerable<string> stored)
    {
        var list = (stored ?? []).ToList();
        return [.. Warnings.Where(f => list.Contains(f, StringComparer.Ordinal) && list.Contains(AcceptedPrefix + f, StringComparer.Ordinal))];
    }

    /// <summary>What the validation stores beside <see cref="LockedMonthUnpaid"/> for one month: the month's locked run.</summary>
    public static string LockedMonth(Guid monthRunId) => LockedMonthPrefix + monthRunId.ToString("N");

    /// <summary>The months (their locked runs) the last validation named for the employee.</summary>
    public static IReadOnlyList<Guid> LockedMonthsOf(IEnumerable<string> stored) =>
        [.. (stored ?? []).Where(f => f.StartsWith(LockedMonthPrefix, StringComparison.Ordinal)).Select(f => Guid.ParseExact(f[LockedMonthPrefix.Length..], "N"))];

    /// <summary>What the validation stores beside <see cref="TaxWordMissing"/> for one pay part.</summary>
    public static string TaxWordPart(string code) => TaxWordPrefix + code;

    /// <summary>The codes of the pay parts the last validation named as said nothing about for tax.</summary>
    public static IReadOnlyList<string> TaxWordParts(IEnumerable<string> stored) =>
        [.. (stored ?? []).Where(f => f.StartsWith(TaxWordPrefix, StringComparison.Ordinal)).Select(f => f[TaxWordPrefix.Length..])];

    /// <summary>The stored flags and acceptances without the details behind them (months, pay parts), for a report.</summary>
    public static IReadOnlyList<string> WithoutDetails(IEnumerable<string> stored) => [.. (stored ?? []).Where(f => !Details.Any(d => f.StartsWith(d.Prefix, StringComparison.Ordinal)))];

    /// <summary>
    /// The stored value after a validation found <paramref name="computed"/>: the flags found, in display order, the details behind them (<see cref="Details"/>), and the acceptance of each warning that is still
    /// raised (an acceptance of a flag that is no longer raised falls away, so a warning raised again later must be accepted again; so does one that did not cover every month or pay part named now, review S1.87 M1).
    /// </summary>
    public static string[] Merge(IEnumerable<string> computed, IEnumerable<string> stored)
    {
        var now = (computed ?? []).ToList();
        var found = Raised(now);
        var before = (stored ?? []).ToList();
        var details = Details.Where(d => found.Contains(d.Flag, StringComparer.Ordinal))
            .SelectMany(d => now.Where(f => f.StartsWith(d.Prefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal), (d, value) => (d.Flag, Value: value)).ToList();
        var kept = found.Where(f => (IsWarning(f) || IsApproval(f)) && before.Contains(AcceptedPrefix + f, StringComparer.Ordinal)
            && details.TrueForAll(d => d.Flag != f || before.Contains(d.Value, StringComparer.Ordinal))).Select(f => AcceptedPrefix + f);
        return [.. found, .. details.Select(d => d.Value), .. kept];
    }
}

/// <summary>Why an employee's pay differs from the comparison run (slice S1.38a Build item 3, FR-HRM-PAY-12): codes the screens translate.</summary>
public static class VarianceCauses
{
    public const string Joiner = "joiner";
    public const string Leaver = "leaver";
    public const string NotInRun = "not_in_run";
    public const string Revision = "revision";
    public const string Inputs = "inputs";
    public const string Attendance = "attendance";
    public const string Tax = "tax";

    public static IReadOnlyList<string> All { get; } = [Joiner, Leaver, NotInRun, Revision, Inputs, Attendance, Tax];
}

/// <summary>
/// The pure rules of comparing a run with an earlier one and of its approval (slice S1.38a Build items 1, 3 and 5; FR-HRM-PAY-11, -12, -13). Thresholds are
/// the customer's settings (no product default: zero or empty means not set, ruling Q2); nothing here holds a business number.
/// </summary>
public static class PayVarianceRules
{
    /// <summary>The change in percent of the earlier amount (two decimals); zero for no change; null when the earlier amount is zero and the current is not.</summary>
    public static decimal? Percent(decimal current, decimal previous)
    {
        var difference = current - previous;
        if (difference == 0m)
        {
            return 0m;
        }

        return previous == 0m ? null : Math.Round(difference * 100m / Math.Abs(previous), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Whether a change is above the threshold: never when the threshold is not set (zero or below) or nothing changed; always when the earlier amount was
    /// zero and the current is not; else when the change, in percent of the earlier amount, is more than the threshold (exact, not rounded).
    /// </summary>
    public static bool Above(decimal current, decimal previous, decimal threshold)
    {
        var difference = current - previous;
        if (threshold <= 0m || difference == 0m)
        {
            return false;
        }

        return previous == 0m || Math.Abs(difference) * 100m > threshold * Math.Abs(previous);
    }

    /// <summary>
    /// The totals the approval request of a run leaves out, because fewer than two people stand behind them and a total of one person is that person's pay (R-2690, WSP-33). The approver reads them on
    /// the run's page; the route still tests them. With a total goes the change in percent, which would give it away.
    /// </summary>
    /// <param name="paid">People with an amount in the run.</param>
    /// <param name="previouslyPaid">People with an amount in the comparison run, or null without one.</param>
    /// <param name="paidEarly">People whose pay the run lowers by an early payment.</param>
    public static IReadOnlyList<string> LeftOut(int paid, int? previouslyPaid, int paidEarly)
    {
        var left = new List<string>();
        if (paid < 2)
        {
            left.Add("total_net");
        }

        if (previouslyPaid < 2)
        {
            left.Add("previous_total_net");
        }

        if (paidEarly > 0 && (paid < 2 || paidEarly < 2))
        {
            left.Add("already_paid");
        }

        if (left.Count > 0 && previouslyPaid is not null)
        {
            left.Add("variance_percent");
        }

        return left;
    }

    /// <summary>
    /// Whether a run needs a second approver (FR-HRM-PAY-13, ruling Q2): its total net is above the pay group's approval threshold, or (when the run has a
    /// comparison run and the variance setting is set) its total net changed by more than the setting's percent.
    /// </summary>
    /// <param name="totalNet">What the run pays out.</param>
    /// <param name="approvalThreshold">The pay group's threshold, or null.</param>
    /// <param name="previousTotalNet">The comparison run's total net, before "already paid".</param>
    /// <param name="dualVariancePercent">The setting's percent.</param>
    /// <param name="alreadyPaid">S1.82a (R-2177): what the run takes off for early payments. Threshold and comparison are both made before it: an early payment alone asks for no second approver, and paying part of a month early never takes the month below the threshold.</param>
    public static bool DualRequired(decimal totalNet, decimal? approvalThreshold, decimal? previousTotalNet, decimal dualVariancePercent, decimal alreadyPaid = 0m) =>
        (approvalThreshold is { } threshold && totalNet + alreadyPaid > threshold)
        || (previousTotalNet is { } previous && Above(totalNet + alreadyPaid, previous, dualVariancePercent));

    /// <summary>
    /// The causes of an employee's change, from the snapshots of both runs (null when the employee is not in that run): joiner (not in the earlier run, or joined
    /// in this period), leaver (separates by the end of this period), not in this run, a compensation revision, other inputs (one-time inputs, adjustments,
    /// overtime, lateness, loans), attendance and leave, and tax (a statutory component changed; given by the caller from the lines).
    /// </summary>
    public static IReadOnlyList<string> Causes(PaySnapshot? previous, PaySnapshot? current, bool statutoryChanged)
    {
        var causes = new List<string>();
        if (current is null)
        {
            return previous is null ? [] : [VarianceCauses.NotInRun];
        }

        if (previous is null || current.Employment.JoiningDate >= current.Run.PeriodStart)
        {
            causes.Add(VarianceCauses.Joiner);
        }

        if (current.Employment.SeparationDate is { } left && left <= current.Run.PeriodEnd)
        {
            causes.Add(VarianceCauses.Leaver);
        }

        if (previous is not null)
        {
            if (!Compensation(previous).SequenceEqual(Compensation(current)))
            {
                causes.Add(VarianceCauses.Revision);
            }

            if (!SameTotals(Inputs(previous, attendance: false), Inputs(current, attendance: false)))
            {
                causes.Add(VarianceCauses.Inputs);
            }

            if (!SameTotals(Inputs(previous, attendance: true), Inputs(current, attendance: true)))
            {
                causes.Add(VarianceCauses.Attendance);
            }
        }

        if (statutoryChanged)
        {
            causes.Add(VarianceCauses.Tax);
        }

        return causes;
    }

    /// <summary>
    /// The cause of one component's change: tax for a statutory component; inputs when an input names the component and its totals changed; a revision when the
    /// component's compensation lines changed; else the employee's joiner or leaver cause, else attendance when attendance changed; null when nothing explains it.
    /// </summary>
    public static string? ComponentCause(Guid componentId, bool statutory, PaySnapshot? previous, PaySnapshot? current, IReadOnlyList<string> employeeCauses)
    {
        ArgumentNullException.ThrowIfNull(employeeCauses);
        if (statutory)
        {
            return VarianceCauses.Tax;
        }

        if (previous is not null && current is not null)
        {
            var before = Inputs(previous, attendance: false).Where(k => k.Key.Component == componentId).ToDictionary(k => k.Key, k => k.Value);
            var after = Inputs(current, attendance: false).Where(k => k.Key.Component == componentId).ToDictionary(k => k.Key, k => k.Value);
            if ((before.Count > 0 || after.Count > 0) && !SameTotals(before, after))
            {
                return VarianceCauses.Inputs;
            }

            if (!Compensation(previous).Where(l => l.Component == componentId).SequenceEqual(Compensation(current).Where(l => l.Component == componentId)))
            {
                return VarianceCauses.Revision;
            }
        }

        foreach (var cause in new[] { VarianceCauses.Joiner, VarianceCauses.Leaver, VarianceCauses.NotInRun, VarianceCauses.Attendance })
        {
            if (employeeCauses.Contains(cause, StringComparer.Ordinal))
            {
                return cause;
            }
        }

        return null;
    }

    /// <summary>Whether the snapshot's attendance totals show no processed day (FR-HRM-PAY-11 "employees without attendance data").</summary>
    public static bool NoAttendance(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return !snapshot.Inputs.Any(i => i.Provider == AttendanceProvider && i.Source == AttendanceDays);
    }

    /// <summary>The provider and source of the attendance results in a snapshot (S1.35a's attendance and leave provider).</summary>
    public const string AttendanceProvider = "attendance";

    public const string AttendanceDays = "hrm.attendance_days";

    /// <summary>The compensation lines of every row in force, in a fixed order (component, row start, amount, percent, units).</summary>
    private static List<(Guid Component, DateOnly From, decimal? Amount, decimal? Percent, decimal? Units)> Compensation(PaySnapshot s) =>
        [.. s.Compensation.SelectMany(c => c.Lines.Select(l => (l.ComponentId, c.ValidFrom, l.Amount, l.Percent, l.Units)))
            .OrderBy(l => l.ComponentId).ThenBy(l => l.ValidFrom).ThenBy(l => l.Amount).ThenBy(l => l.Percent).ThenBy(l => l.Units)];

    /// <summary>The input totals by provider, name and component: the attendance provider's alone, or every other provider's.</summary>
    private static Dictionary<(string Provider, string? Name, Guid? Component), (decimal Amount, decimal Units, decimal Value)> Inputs(PaySnapshot s, bool attendance) =>
        s.Inputs.Where(i => (i.Provider == AttendanceProvider) == attendance && i.Provider != EarlySalaryRules.Provider) // S1.82a (R-2177): already paid is no change of the month's pay
            .GroupBy(i => (i.Provider, i.Name, i.ComponentId))
            .ToDictionary(g => g.Key, g => (g.Sum(i => i.Amount ?? 0m), g.Sum(i => i.Units ?? 0m), g.Sum(i => i.Value ?? 0m)));

    private static bool SameTotals<TKey>(Dictionary<TKey, (decimal Amount, decimal Units, decimal Value)> a, Dictionary<TKey, (decimal Amount, decimal Units, decimal Value)> b)
        where TKey : notnull =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other) && other == kv.Value);
}

/// <summary>The pure rule of who may complete a payroll run's approval (slice S1.38a Build item 5; FR-HRM-PAY-13, FR-XM-32).</summary>
public static class PayApprovalRules
{
    /// <summary>
    /// Whether the approvals were given by at least two different people: two approvals whose deciders and the people they acted for (a delegate's delegator)
    /// share nobody. One person approving two steps, or a delegate approving for someone who already approved, is one person.
    /// </summary>
    public static bool TwoDistinct(IReadOnlyList<(Guid By, Guid? For)> approvals)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        for (var i = 0; i < approvals.Count; i++)
        {
            for (var j = i + 1; j < approvals.Count; j++)
            {
                var first = new HashSet<Guid> { approvals[i].By };
                if (approvals[i].For is { } a)
                {
                    first.Add(a);
                }

                if (!first.Contains(approvals[j].By) && (approvals[j].For is not { } b || !first.Contains(b)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
