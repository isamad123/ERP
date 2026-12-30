using System.Globalization;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// A day of a locked period as it should have been (slice S1.39a Build item 1): the newest decided attendance adjustment's corrected result of the date (S1.31
/// <c>new_summary</c>): the result (null when nothing states one), the minutes worked, the payable overtime minutes and the unpaid leave (in the unit of the leave
/// type: days, or hours for leave counted in hours). <paramref name="OvertimeMultiplier"/> is the rate of the day's overtime entry when one exists (the locked day
/// had no payable overtime to take it from).
/// </summary>
public sealed record RetroDay(DateOnly Date, string? Result, int WorkedMinutes, int OvertimeMinutes, decimal UnpaidLeave, decimal? OvertimeMultiplier = null);

/// <summary>
/// The facts of a locked period as they stand now (slice S1.39a Build item 1, ruling Q1): what replaces the frozen facts of the original run's snapshot in the
/// what-if calculation. A null part keeps the frozen one. <see cref="Compensation"/> replaces the compensation rows (a backdated revision); its structure rows and
/// components are added to the frozen ones when the snapshot lacks them (a new structure or component), never in place of a frozen one. <see cref="Employment"/>
/// and <see cref="Assignments"/> replace the employment's days and assignments (a backdated employment change). <see cref="Days"/> replace the attendance, leave
/// and overtime items of their dates (an approved attendance or leave adjustment). <see cref="Lateness"/> names the lateness deductions that corrections took back or lowered: the row and the minutes
/// left of it, 0 when nothing is left (G7, R-3760); the others stay as frozen.
/// </summary>
public sealed record RetroFacts(
    IReadOnlyList<SnapshotCompensation>? Compensation,
    IReadOnlyList<SnapshotStructureRow> StructureRows,
    IReadOnlyList<SnapshotComponent> Components,
    SnapshotEmployment? Employment,
    IReadOnlyList<SnapshotAssignment>? Assignments,
    IReadOnlyList<RetroDay> Days,
    IReadOnlyDictionary<Guid, int>? Lateness = null)
{
    public static RetroFacts None { get; } = new(null, [], [], null, null, []);
}

/// <summary>
/// One component's difference in one locked period (slice S1.39a Build item 1): what the period paid (the original snapshot calculated again), what it should have
/// paid (the what-if), what earlier retroactive adjustments of the period already carry (pending or applied, any cause), and the difference still owed
/// (<c>whatIf - paid - adjusted</c>; positive pays more, negative recovers; for a deduction component positive deducts more).
/// </summary>
public sealed record RetroDifference(Guid ComponentId, string Code, string Kind, decimal Paid, decimal WhatIf, decimal Adjusted, decimal Amount);

/// <summary>
/// The arrears and retroactive differences (slice S1.39a Build item 1, ruling Q1; FR-HRM-PAY-06, -16, -33, FR-XM-26): a locked period is calculated again from the
/// original run's stored snapshot, by today's engine, twice: as frozen (what the period paid) and with the facts that changed put in place (what it should have paid).
/// The difference per component, less what earlier adjustments of the period already carry, is what is still owed: a true-up, so working a period out again after
/// any number of causes gives each difference exactly once and nothing when nothing changed. Only this period's own pay counts: statutory lines are worked out
/// again by their calculators in the run that pays the arrears (S1.36 decides the tax of arrears from the line's period, R-247; contributions wait for R-441),
/// lines that were themselves arrears of an earlier period are not compared, and informational lines carry no money. Pure: no database, no clock.
/// </summary>
public static class RetroRules
{
    private const string P = "errors.hrm.pay.retro.";

    /// <summary>A corrected day has payable overtime but no rate to weigh it by (the locked day had none and no overtime entry of the date names one).</summary>
    public const string OvertimeRateUnknown = P + "overtime_rate_unknown";

    /// <summary>The original result or its what-if could not be calculated (the problems are listed with it).</summary>
    public const string Incomplete = P + "incomplete";

    /// <summary>The period's run has no stored snapshot of the employee.</summary>
    public const string NoSnapshot = P + "no_snapshot";

    /// <summary>Every problem key of the retroactive calculation (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } = [OvertimeRateUnknown, Incomplete, NoSnapshot];

    /// <summary>The cause types an adjustment names (<c>hrm.retro_adjustments.cause_type</c>).</summary>
    public static class Causes
    {
        /// <summary>A backdated salary arrangement or revision: the cause id is the new <c>hrm.compensation_assignments</c> row (S1.34b).</summary>
        public const string Compensation = "hrm.compensation_assignments";

        /// <summary>An approved attendance or leave adjustment of a locked period: the cause id is the <c>hrm.attendance_adjustments</c> row (S1.31).</summary>
        public const string AttendanceAdjustment = "hrm.attendance_adjustments";

        /// <summary>A backdated employment change: the cause id is the <c>hrm.employment_events</c> row (CR-096).</summary>
        public const string EmploymentEvent = "hrm.employment_events";

        /// <summary>A run of the job <c>hrm.retro_calculate</c> asked by payroll: the cause id is the job run.</summary>
        public const string Job = "hrm.retro_calculate";

        /// <summary>
        /// The lock of a run worked its own period out again (review S1.39a findings 1 and 2): a fact changed after its snapshot, or the period already carried
        /// adjustments when it was reopened and calculated again; the cause id is the run.
        /// </summary>
        public const string Lock = "hrm.pay_runs";

        public static IReadOnlyList<string> All { get; } = [Compensation, AttendanceAdjustment, EmploymentEvent, Job, Lock];
    }

    /// <summary>The input items a corrected day replaces: the attendance provider's day and leave quantities and every overtime item of the date.</summary>
    private static readonly string[] DayNames =
    [
        PayInputNames.WorkedDays, PayInputNames.AbsentDays, PayInputNames.WorkedHours, PayInputNames.UnpaidLeaveDays, PayInputNames.UnpaidLeaveHours,
    ];

    /// <summary>The provider codes of S1.35a whose dated items a corrected day replaces (<c>AttendanceLeaveInputProvider</c>, <c>OvertimeInputProvider</c>).</summary>
    public const string AttendanceProvider = "attendance";

    public const string OvertimeProvider = "overtime";

    /// <summary>The provider of unpaid absent days (S1.54b G1, <c>AbsenceInputProvider</c>).</summary>
    public const string AbsenceProvider = "absence";

    /// <summary>The provider of lateness deductions (S1.29b, <c>LatenessInputProvider</c>).</summary>
    public const string LatenessProvider = "lateness";

    /// <summary>A day's share of worked days: present, late and on duty count one, a half day one half (CR-093 S1.35a detail; the attendance provider's rule).</summary>
    public static decimal Worked(string? result) => result switch
    {
        "present" or "late" or "on_duty" => 1m,
        "half_day" => 0.5m,
        _ => 0m,
    };

    /// <summary>The original snapshot as today's engine reads it: the same facts, the engine's current version (differences come from the facts only, never from the engine).</summary>
    public static PaySnapshot Current(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // S1.54b G8: the recovery cap is left out on both sides of a what-if, so a loan installment never becomes a retroactive difference (installments follow the run, R-490).
        // S1.82a (CR-201): so is what was paid early: the early payment ledger carries its own balance, so a difference here would take the same money twice.
        return snapshot with { EngineVersion = PayEngine.Version, RecoveryCapPercent = null, Inputs = snapshot.Inputs.Any(i => i.Provider == EarlySalaryRules.Provider)
            ? [.. snapshot.Inputs.Where(i => i.Provider != EarlySalaryRules.Provider)] : snapshot.Inputs };
    }

    /// <summary>The what-if snapshot: the original's frozen facts with <paramref name="facts"/> put in place, read by today's engine; problems a fact cannot be put in place with.</summary>
    public static (PaySnapshot Snapshot, IReadOnlyList<PayProblem> Problems) WhatIf(PaySnapshot original, RetroFacts facts)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(facts);
        var problems = new List<PayProblem>();
        var s = Current(original);
        if (facts.Compensation is { } compensation)
        {
            var rows = s.StructureRows.ToList();
            rows.AddRange(facts.StructureRows.Where(r => rows.All(x => x.Id != r.Id)));
            var components = s.Components.ToList();
            components.AddRange(facts.Components.Where(c => components.All(x => x.ComponentId != c.ComponentId)));
            s = s with
            {
                Compensation = compensation,
                StructureRows = [.. rows.OrderBy(r => r.StructureId).ThenBy(r => r.ValidFrom).ThenBy(r => r.Order).ThenBy(r => r.Id)],
                Components = [.. components.OrderBy(c => c.Code, StringComparer.Ordinal)],
            };
        }

        if (facts.Employment is { } employment)
        {
            s = s with { Employment = employment, Assignments = facts.Assignments ?? s.Assignments };
        }

        if (facts.Days.Count > 0)
        {
            var inputs = s.Inputs.ToList();
            foreach (var day in facts.Days.Where(d => d.Date >= s.Run.PeriodStart && d.Date <= s.Run.PeriodEnd).OrderBy(d => d.Date))
            {
                var old = inputs.Where(i => i.EmploymentId == s.Employment.EmploymentId && i.Date == day.Date
                                            && ((i.Provider == AttendanceProvider && i.Name is { } n && DayNames.Contains(n, StringComparer.Ordinal)) || i.Provider == OvertimeProvider)).ToList();
                inputs.RemoveAll(old.Contains);
                // S1.54b G1: an unpaid absent day stays only while the corrected day is still an absence with no work; a day corrected to absent is never made unpaid
                // afterwards (its deduction needed the payroll officer's approval in its own run).
                if (day.Result != "absent" || day.WorkedMinutes > 0 || day.UnpaidLeave > 0m)
                {
                    inputs.RemoveAll(i => i.EmploymentId == s.Employment.EmploymentId && i.Date == day.Date && i.Provider == AbsenceProvider);
                }

                inputs.AddRange(DayItems(s.Employment.EmploymentId, day, old, problems));
            }

            s = s with { Inputs = inputs };
        }

        if (facts.Lateness is { Count: > 0 } lateness)
        {
            // Never larger than what the run read, whatever the deduction says today.
            s = s with
            {
                Inputs = [.. s.Inputs.Where(i => !(Of(i) is 0))
                    .Select(i => Of(i) is { } minutes && i.Name == PayInputNames.LateDeductionMinutes ? i with { Value = Math.Min(i.Value ?? 0m, minutes) } : i)],
            };

            int? Of(PayInputItem i) => i.Provider == LatenessProvider && i.SourceId is { } id && lateness.TryGetValue(id, out var left) ? left : null;
        }

        return (s, problems);
    }

    /// <summary>The input items of a corrected day, as the S1.35a providers would have given them from the corrected result.</summary>
    private static IEnumerable<PayInputItem> DayItems(Guid employmentId, RetroDay day, List<PayInputItem> old, List<PayProblem> problems)
    {
        const string Days = "hrm.attendance_days";
        if (Worked(day.Result) is var worked and > 0m)
        {
            yield return new PayInputItem(employmentId, AttendanceProvider, Days, null, PayInputNames.WorkedDays, worked, day.Date);
        }

        if (day.Result == "absent")
        {
            yield return new PayInputItem(employmentId, AttendanceProvider, Days, null, PayInputNames.AbsentDays, 1m, day.Date);
        }

        if (day.WorkedMinutes > 0)
        {
            yield return new PayInputItem(employmentId, AttendanceProvider, Days, null, PayInputNames.WorkedHours, PayRounding.Internal(day.WorkedMinutes / 60m), day.Date);
        }

        if (day.UnpaidLeave > 0m)
        {
            // In the unit the leave was read in (days, or hours for leave counted in hours), from the same request where the locked day had one.
            var leave = old.FirstOrDefault(i => i.Name is PayInputNames.UnpaidLeaveDays or PayInputNames.UnpaidLeaveHours);
            yield return new PayInputItem(employmentId, AttendanceProvider, leave?.Source ?? "hrm.leave_requests", leave?.SourceId, leave?.Name ?? PayInputNames.UnpaidLeaveDays, day.UnpaidLeave, day.Date);
        }

        if (day.OvertimeMinutes > 0)
        {
            // The rate of the locked day's overtime (weighted hours over minutes), else the rate of the day's overtime entry; never a guess.
            var hours = old.Where(i => i.Provider == OvertimeProvider && i.Name == PayInputNames.OvertimeHours).Sum(i => i.Value ?? 0m);
            var minutes = old.Where(i => i.Provider == OvertimeProvider && i.Name == PayInputNames.OvertimeMinutes).Sum(i => i.Value ?? 0m);
            decimal? multiplier = minutes > 0m ? PayRounding.Internal(hours * 60m / minutes) : day.OvertimeMultiplier;
            if (multiplier is not { } m)
            {
                problems.Add(new PayProblem(OvertimeRateUnknown, day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                yield break;
            }

            var entry = old.FirstOrDefault(i => i.Provider == OvertimeProvider);
            yield return new PayInputItem(employmentId, OvertimeProvider, "hrm.overtime_entries", entry?.SourceId, PayInputNames.OvertimeHours, PayRounding.Internal(day.OvertimeMinutes * m / 60m), day.Date);
            yield return new PayInputItem(employmentId, OvertimeProvider, "hrm.overtime_entries", entry?.SourceId, PayInputNames.OvertimeMinutes, day.OvertimeMinutes, day.Date);
        }
    }

    /// <summary>
    /// The differences still owed per component (ordered by code): this period's own non-statutory pay of the what-if, less the same of the original calculated again,
    /// less what earlier adjustments of the period carry. Components without a difference are left out.
    /// </summary>
    public static IReadOnlyList<RetroDifference> Differences(PayCalculation paid, PayCalculation whatIf, IReadOnlyDictionary<Guid, decimal> adjusted, IReadOnlyList<SnapshotComponent> components)
    {
        ArgumentNullException.ThrowIfNull(paid);
        ArgumentNullException.ThrowIfNull(whatIf);
        ArgumentNullException.ThrowIfNull(adjusted);
        ArgumentNullException.ThrowIfNull(components);
        var before = Own(paid);
        var after = Own(whatIf);
        var known = components.ToDictionary(c => c.ComponentId);
        var list = new List<RetroDifference>();
        foreach (var id in before.Keys.Union(after.Keys).Union(adjusted.Keys))
        {
            var p = before.GetValueOrDefault(id);
            var w = after.GetValueOrDefault(id);
            var a = adjusted.GetValueOrDefault(id);
            var amount = w.Amount - p.Amount - a;
            if (amount == 0m)
            {
                continue;
            }

            var code = w.Code ?? p.Code ?? known.GetValueOrDefault(id)?.Code ?? id.ToString();
            var kind = w.Kind ?? p.Kind ?? known.GetValueOrDefault(id)?.Kind ?? "earning";
            list.Add(new RetroDifference(id, code, kind, p.Amount, w.Amount, a, amount));
        }

        return [.. list.OrderBy(d => d.Code, StringComparer.Ordinal)];
    }

    // This period's own pay per component: not statutory, not arrears of an earlier period, not informational.
    private static Dictionary<Guid, (decimal Amount, string? Code, string? Kind)> Own(PayCalculation calc) =>
        calc.Lines.Where(l => !l.Statutory && l.PeriodStart is null && l.Kind != "informational")
            .GroupBy(l => l.ComponentId)
            .ToDictionary(g => g.Key, g => (g.Sum(l => l.Amount), (string?)g.First().Code, (string?)g.First().Kind));
}
