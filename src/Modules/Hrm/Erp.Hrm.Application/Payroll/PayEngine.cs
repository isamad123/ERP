using System.Globalization;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// A result line: the component, its amount rounded to the currency's minor unit, and the quantity and rate where the method has them. <paramref name="PeriodStart"/>
/// (S1.39a): the first day of the earlier period an arrears line belongs to (a retroactive difference, <c>pay_result_lines.period_start</c>); null for this period's own pay.
/// </summary>
public sealed record PayLine(Guid ComponentId, string Code, string Kind, int PayslipOrder, decimal Amount, decimal? Units, decimal? Rate, bool Statutory, DateOnly? PeriodStart = null);

/// <summary>Why an employee could not be calculated: a localization key and the component (or name) it is about.</summary>
public sealed record PayProblem(string Key, string? Subject = null);

/// <summary>One step of the calculation for the trace (S1.35b stores it in <c>hrm.pay_traces</c>): the component, the kind of step and its text.</summary>
public sealed record PayTraceStep(string? Component, string Step, string Text);

/// <summary>
/// What the engine worked out for one employee: complete or not (with the problems), the lines, the totals (gross earnings, reimbursements, deductions,
/// net = gross + reimbursements - deductions, employer cost = employer contributions), worked and paid days, the named inputs used, the calculators'
/// facts and the trace steps.
/// </summary>
public sealed record PayCalculation(
    bool Complete,
    IReadOnlyList<PayProblem> Problems,
    IReadOnlyList<PayLine> Lines,
    decimal Gross,
    decimal Reimbursements,
    decimal Deductions,
    decimal Net,
    decimal EmployerCost,
    decimal WorkedDays,
    decimal PaidDays,
    IReadOnlyDictionary<string, decimal> Inputs,
    IReadOnlyDictionary<string, decimal> Facts,
    IReadOnlyList<PayTraceStep> Trace,
    string EngineVersion)
{
    /// <summary>S1.54b G8: the input items the recovery cap carried forward (left out of the lines; their providers must not mark them as used).</summary>
    public IReadOnlyList<PayInputItem> Deferred { get; init; } = [];

    /// <summary>S1.82a (CR-201): for an early salary release, the projected month as a regular run would work it out from the assumed days; provisional, never part of the result's lines or totals.</summary>
    public PayCalculation? Projection { get; init; }

    /// <summary>S1.82a: what the result took off for early payments and what it carries forward, one entry per release (this month's first).</summary>
    public IReadOnlyList<EarlyTaken> EarlyReleases { get; init; } = [];
}

/// <summary>
/// The payroll calculation (slice S1.35 Build items 4 to 6; FR-HRM-PAY-03, -05, -31): a pure function of a <see cref="PaySnapshot"/> and the registered
/// statutory calculators. No database, no clock, no floating point; the same snapshot gives the same lines to the last paisa.
/// <list type="number">
/// <item>The period is cut into segments where the employee's compensation, structure rows or component versions change inside the days employed
/// (mid-month changes); the first segment reaches back to the period's start and the last to its end, so joiners and leavers are segments too.</item>
/// <item>In each segment the structure's components are worked out in their order of evaluation as full-period values: fixed (the line's amount, else
/// the structure's default), percent of the base components, formula (the S1.35 grammar over components and named inputs), table lookup (the bracket
/// of a non-statutory table that holds the earnings worked out before it: fixed amount plus rate times the excess over the lower bound), per day
/// (rate times paid days), per hour (rate times worked hours), attendance-linked (rate times worked days over planned working days), manual (inputs only).
/// Statutory components are left to their calculator.</item>
/// <item>Each component's own pro-rata rule (its latest version in the period) turns the segment values into its amount: <c>none</c> takes the last
/// segment's value; the other rules weigh each segment by its counted days less the missing ones (days not employed, unpaid leave) against the rule's
/// divisor: the period's calendar days, its planned working days, 30, or the custom divisor with its day count. A whole period gives the full value
/// exactly.</item>
/// <item>One-time and provider amounts are added to their components; an amount for an earlier period (an arrears item, S1.39a) is a line of its own per
/// component and period, never merged with this period's pay; every amount is rounded to the currency's minor unit by the run's mode.</item>
/// <item>Statutory components, in order, are asked of the one calculator that handles each; with none the employee is incomplete (never zero).</item>
/// </list>
/// S1.82a (version unchanged, R-2102): step 6 takes early payments off the net (<see cref="PayCalculation.EarlyReleases"/>), and an early salary release pays a share of a projected month
/// (<see cref="PayCalculation.Projection"/>); a snapshot without either is worked out exactly as before.
/// S1.54b (version <c>S1.54b.1</c>, CR-126): the named inputs <c>unpaid_absent_days</c> and <c>absent_day_divisor</c> (gap G1) and the loan recovery cap (gap G8:
/// <see cref="PaySnapshot.RecoveryCapPercent"/>, installments taken whole and oldest first while they fit, the rest in <see cref="PayCalculation.Deferred"/>).
/// S1.39b (version <c>S1.39b.1</c>): an employee of an off-cycle run paid only the run's own inputs (<see cref="PaySnapshot.InputsOnly"/>: a bonus, an advance, a
/// correction of arrears) gets no recurring pay: step 2 keeps only the statutory rows, nothing is pro-rated, the inputs are the lines, worked and paid days are zero, and
/// the calculators are told (<see cref="StatutoryContext.OffCycle"/>); having no compensation row is then not a problem (the statutory rows come from the last one there is).
/// </summary>
public static class PayEngine
{
    /// <summary>The engine and grammar version stored in every snapshot (ruling Q1); a change of the calculation rules is a new version.</summary>
    public const string Version = "S1.54b.1";

    /// <summary>The provider whose component amounts a recovery cap limits (S1.54b G8: the loan installments of S1.41).</summary>
    public const string RecoveryProvider = "loans";

    private const string P = "errors.hrm.pay.calc.";
    public const string EngineVersionDiffers = P + "engine_version";
    public const string NotEmployed = P + "not_employed";
    public const string NoCompensation = P + "no_compensation";
    public const string CurrencyRateMissing = P + "currency_rate_missing";

    /// <summary>S1.75b (R-2057, R-2066): a converted amount of a component that carries a statutory flag or a tax label: never guessed, the employee is incomplete.</summary>
    public const string ConvertedStatutory = P + "converted_statutory";

    /// <summary>S1.75b (R-2065): a component read from a table of amounts inside a compensation in another currency (the table is in the company's currency).</summary>
    public const string ConvertedTable = P + "converted_table";
    public const string ComponentMissing = P + "component_missing";
    public const string ComponentIncomplete = P + "component_incomplete";
    public const string FormulaInvalid = P + "formula_invalid";
    public const string UsesStatutory = P + "uses_statutory";
    public const string InputUnknown = P + "input_unknown";
    public const string TableMissing = P + "table_missing";
    public const string TableNeedsCalculator = P + "table_needs_calculator";
    public const string TableRowMissing = P + "table_row_missing";
    public const string PlanMissing = P + "plan_missing";
    public const string NoCountedDays = P + "no_counted_days";
    public const string InputRateMissing = P + "input_rate_missing";
    public const string InputOnStatutory = P + "input_on_statutory";
    public const string PassThroughFlagged = P + "pass_through_flagged";
    public const string StatutoryCalculatorMissing = P + "statutory_calculator_missing";
    public const string StatutoryCalculatorAmbiguous = P + "statutory_calculator_ambiguous";
    public const string StatutoryNegative = P + "statutory_negative";
    public const string ProRataNotApplicable = P + "pro_rata_not_applicable";

    /// <summary>S1.82a: a component of an early salary release is missing, of the wrong kind, statutory, flagged, or carries another line of the same result.</summary>
    public const string EarlyComponent = P + "early_component";

    /// <summary>S1.82a: the projected net leaves nothing to pay early.</summary>
    public const string EarlyNothing = P + "early_nothing";

    /// <summary>Every problem key (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } =
    [
        EngineVersionDiffers, NotEmployed, NoCompensation, CurrencyRateMissing, ConvertedStatutory, ConvertedTable, ComponentMissing, ComponentIncomplete, FormulaInvalid, UsesStatutory, InputUnknown,
        TableMissing, TableNeedsCalculator, TableRowMissing, PlanMissing, NoCountedDays, InputRateMissing, InputOnStatutory, StatutoryCalculatorMissing,
        StatutoryCalculatorAmbiguous, StatutoryNegative, ProRataNotApplicable, EarlyComponent, EarlyNothing,
    ];

    /// <summary>Whether any of the versions counts working days (so the snapshot must hold the plan).</summary>
    public static bool NeedsPlan(IEnumerable<SnapshotVersion> versions) => versions.Any(v =>
        v.ProRataRule == "working_days" || (v.ProRataRule == "custom" && v.ProRataCount == "working_days") || v.Method == "attendance_linked"
        || (v.Formula is { } f && f.Contains("$" + PayInputNames.WorkingDays, StringComparison.Ordinal)));

    private sealed record Segment(DateOnly Start, DateOnly End, DateOnly Ref, SnapshotCompensation? Compensation, Dictionary<Guid, decimal> Full, Dictionary<Guid, SnapshotVersion> Versions);

    public static PayCalculation Calculate(PaySnapshot s, IReadOnlyList<IStatutoryCalculator> calculators)
    {
        ArgumentNullException.ThrowIfNull(s);
        try
        {
            return CalculateEmployee(s, calculators);
        }
        catch (OverflowException)
        {
            // An amount too large for decimal arithmetic (a typing error of many digits): this employee is incomplete, the batch goes on (review S1.35a finding 12).
            return new PayCalculation(false, [new PayProblem(FormulaLanguage.Overflow)], [], 0m, 0m, 0m, 0m, 0m, 0m, 0m,
                new Dictionary<string, decimal>(), new Dictionary<string, decimal>(), [], s.EngineVersion);
        }
    }

    private static PayCalculation CalculateEmployee(PaySnapshot s, IReadOnlyList<IStatutoryCalculator> calculators)
    {
        ArgumentNullException.ThrowIfNull(calculators);
        if (s.EarlySalary is { } release && s.Scope == PayMemberScopes.EarlySalary)
        {
            return CalculateEarlySalary(s, release, calculators);
        }

        var problems = new List<PayProblem>();
        var trace = new List<PayTraceStep>();
        var lines = new List<PayLine>();
        var deferred = new List<PayInputItem>();
        var earlyTaken = new List<EarlyTaken>();
        var facts = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        var mode = PayRounding.Mode(s.Run.RoundingMode);
        var run = s.Run;
        if (s.EngineVersion != Version)
        {
            problems.Add(new PayProblem(EngineVersionDiffers, s.EngineVersion));
        }

        var periodDays = Days(run.PeriodStart, run.PeriodEnd).ToList();
        var employed = new HashSet<DateOnly>(s.Employment.Employed.SelectMany(r => Days(r.From, r.To)).Where(d => d >= run.PeriodStart && d <= run.PeriodEnd));
        var nonWorking = new HashSet<DateOnly>(s.Days.NonWorking);
        var components = s.Components.ToDictionary(c => c.ComponentId);

        // Unpaid leave by date (a day counts at most once), and the named inputs: each provider's quantities summed per name, plus the engine's own.
        var unpaid = new Dictionary<DateOnly, decimal>();
        var inputs = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var name in PayInputNames.BuiltIn)
        {
            inputs[name] = 0m;
        }

        // A dated quantity counts only on a day the employee is employed in the run's pay group: after a move to another group in the period
        // each run counts its own days (review S1.35a finding 3).
        foreach (var item in s.Inputs.Where(i => i.Name is not null && i.Value is not null && (i.Date is not { } on || employed.Contains(on))))
        {
            inputs[item.Name!] = inputs.GetValueOrDefault(item.Name!) + item.Value!.Value;
            if (item.Name == PayInputNames.UnpaidLeaveDays && item.Date is { } d)
            {
                unpaid[d] = Math.Min(1m, unpaid.GetValueOrDefault(d) + item.Value.Value);
            }
        }

        inputs[PayInputNames.PeriodDays] = periodDays.Count;
        inputs[PayInputNames.WorkingDays] = periodDays.Count(d => !nonWorking.Contains(d));
        inputs[PayInputNames.EmployedDays] = employed.Count;
        inputs[PayInputNames.UnpaidLeaveDays] = unpaid.Values.Sum();
        inputs[PayInputNames.PaidDays] = employed.Count - unpaid.Values.Sum();
        trace.Add(new PayTraceStep(null, "inputs", string.Join(", ", inputs.Select(kv => Invariant($"${kv.Key} = {kv.Value}")))));

        if (s.PassThrough)
        {
            PassOn();
            return Finish();
        }

        if (employed.Count == 0)
        {
            problems.Add(new PayProblem(NotEmployed));
            return Finish();
        }

        var first = employed.Min();
        var last = employed.Max();
        if (!s.Days.PlanRead && NeedsPlan(s.Components.SelectMany(c => c.Versions)))
        {
            problems.Add(new PayProblem(PlanMissing));
        }

        // 1. Segments: a change of compensation, structure row or version inside the employed days starts a new one.
        var changes = new SortedSet<DateOnly>();
        void Change(DateOnly? d)
        {
            if (d is { } x && x > first && x <= last)
            {
                changes.Add(x);
            }
        }

        foreach (var c in s.Compensation)
        {
            Change(c.ValidFrom);
            Change(c.ValidTo);
        }

        foreach (var r in s.StructureRows)
        {
            Change(r.ValidFrom);
            Change(r.ValidTo);
        }

        foreach (var v in s.Components.SelectMany(c => c.Versions))
        {
            Change(v.ValidFrom);
            Change(v.ValidTo);
        }

        var starts = new List<DateOnly> { run.PeriodStart };
        starts.AddRange(changes);
        var segments = new List<Segment>();
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1].AddDays(-1) : run.PeriodEnd;
            var refDay = start < first ? first : start;
            var comp = s.Compensation.FirstOrDefault(c => InForce(c.ValidFrom, c.ValidTo, refDay));
            segments.Add(new Segment(start, end, refDay, comp, [], []));
        }

        var inputsOnly = s.InputsOnly;
        if (segments.All(g => g.Compensation is null) && !inputsOnly)
        {
            problems.Add(new PayProblem(NoCompensation));
            return Finish();
        }

        if (inputsOnly)
        {
            trace.Add(new PayTraceStep(null, "scope", "off-cycle: only the run's own inputs are paid; no recurring pay"));
        }

        // 2. Full-period values per segment, in the structure's order of evaluation; statutory rows are kept for step 5.
        var lastWithPay = segments.LastOrDefault(g => g.Compensation is not null);
        var statutoryRows = new List<(SnapshotStructureRow Row, SnapshotComponent Component, SnapshotVersion Version)>();
        var rateOf = new Dictionary<Guid, (decimal? Rate, decimal? Units)>();
        var converted = new HashSet<Guid>(); // S1.75b: the components that hold an amount converted from another currency
        foreach (var seg in segments.Where(g => g.Compensation is not null))
        {
            var comp = seg.Compensation!;
            var fx = FxOf(comp);
            if (comp.CurrencyCode != run.CurrencyCode && !inputsOnly && fx is null)
            {
                Add(new PayProblem(CurrencyRateMissing, comp.CurrencyCode));
            }

            var rows = s.StructureRows.Where(r => r.StructureId == comp.StructureId && InForce(r.ValidFrom, r.ValidTo, seg.Ref))
                .OrderBy(r => r.Order).ThenBy(r => components.GetValueOrDefault(r.ComponentId)?.Code, StringComparer.Ordinal).ToList();
            foreach (var row in rows)
            {
                if (!components.TryGetValue(row.ComponentId, out var c))
                {
                    Add(new PayProblem(ComponentMissing, row.ComponentId.ToString()));
                    continue;
                }

                if (c.Versions.FirstOrDefault(v => InForce(v.ValidFrom, v.ValidTo, seg.Ref)) is not { } version)
                {
                    Add(new PayProblem(ComponentIncomplete, c.Code));
                    continue;
                }

                seg.Versions[c.ComponentId] = version;
                if (version.IsStatutory)
                {
                    if (seg == lastWithPay)
                    {
                        statutoryRows.Add((row, c, version));
                    }

                    continue;
                }

                if (inputsOnly)
                {
                    continue; // S1.39b: an off-cycle employee is paid no recurring component
                }

                var line = comp.Lines.FirstOrDefault(l => l.ComponentId == c.ComponentId);
                if (fx is not null && version.Method == "table_lookup")
                {
                    Add(new PayProblem(ConvertedTable, c.Code));
                    continue;
                }

                var value = Method(seg, c, version, row, line);
                if (value is { } v)
                {
                    seg.Full[c.ComponentId] = v;
                }
            }

            if (fx is not null && !inputsOnly)
            {
                Convert(seg, fx);
            }
        }

        // 3. Each component's pro-rata rule over the segments (its version in force on the last day it has one).
        var amounts = new Dictionary<Guid, decimal>();
        foreach (var id in segments.SelectMany(g => g.Full.Keys).Distinct().OrderBy(i => components[i].Code, StringComparer.Ordinal))
        {
            var c = components[id];
            var version = segments.Last(g => g.Versions.ContainsKey(id)).Versions[id];
            amounts[id] = ProRata(c, version, id);
        }

        // 4. Amounts from inputs (one-time inputs, provider amounts), then rounding to the currency's minor unit. An item for an earlier period (arrears, S1.39a)
        // keeps its own line per component and period: it is never added to this period's amount of the component.
        var arrears = new Dictionary<(Guid Id, DateOnly Period), decimal>();
        var componentInputs = s.Inputs.Where(i => i.ComponentId is not null && i.Provider != EarlySalaryRules.Provider).OrderBy(i => i.Provider, StringComparer.Ordinal).ThenBy(i => i.SourceId).ToList();
        var loansTaken = 0m;

        // S1.54b G8 (CR-126): with a recovery cap, loan installments are taken after every other amount, whole and oldest first, while they fit in the cap's share of
        // gross earnings; the rest are carried forward (left out of the result, so their installments stay due for the next run).
        var capped = s.RecoveryCapPercent is > 0m && !s.InputsOnly
            ? componentInputs.Where(i => i.Provider == RecoveryProvider && i.PeriodStart is null && i.Amount is not null).OrderBy(i => i.Rank ?? int.MaxValue).ThenBy(i => i.SourceId).ToList()
            : [];
        foreach (var item in componentInputs.Where(i => !capped.Contains(i)))
        {
            AddInput(item);
        }

        if (capped.Count > 0)
        {
            var earnings = amounts.Where(a => components[a.Key].Kind == "earning").Sum(a => a.Value)
                           + arrears.Where(a => components[a.Key.Id].Kind == "earning").Sum(a => a.Value);
            var room = PayRounding.Internal(Math.Max(0m, earnings) * s.RecoveryCapPercent!.Value / 100m);
            var taken = 0m;
            var stopped = false;
            foreach (var item in capped)
            {
                if (!stopped && taken + item.Amount!.Value <= room)
                {
                    taken += item.Amount.Value;
                    loansTaken = taken;
                    AddInput(item);
                    continue;
                }

                stopped = true;
                deferred.Add(item);
                trace.Add(new PayTraceStep(components.GetValueOrDefault(item.ComponentId!.Value)?.Code, "recovery_cap",
                    Invariant($"{item.Provider}/{item.Source}: {item.Amount} carried forward (cap {s.RecoveryCapPercent}% of earnings {earnings} = {room}; taken {taken})")));
            }
        }

        void AddInput(PayInputItem item)
        {
            var id = item.ComponentId!.Value;
            if (!components.TryGetValue(id, out var c) || c.Versions.LastOrDefault(v => v.ValidFrom <= last) is not { } version || version.ValidTo is { } to && to <= first)
            {
                Add(new PayProblem(ComponentIncomplete, components.GetValueOrDefault(id)?.Code ?? id.ToString()));
                return;
            }

            if (version.IsStatutory)
            {
                Add(new PayProblem(InputOnStatutory, c.Code));
                return;
            }

            decimal amount;
            if (item.Amount is { } a)
            {
                amount = a;
            }
            else if (item.Units is { } u && RateFor(id) is { } rate)
            {
                amount = PayRounding.Internal(u * rate);
            }
            else
            {
                Add(new PayProblem(InputRateMissing, c.Code));
                return;
            }

            if (item.Converted == true)
            {
                converted.Add(id); // R-2185: arrears of a month that was paid at an exchange rate are converted money too
            }

            if (item.PeriodStart is { } earlier)
            {
                arrears[(id, earlier)] = arrears.GetValueOrDefault((id, earlier)) + amount;
                trace.Add(new PayTraceStep(c.Code, "input", Invariant($"{item.Provider}/{item.Source}: {amount} for the period from {earlier:yyyy-MM-dd}")));
                return;
            }

            amounts[id] = amounts.GetValueOrDefault(id) + amount;
            trace.Add(new PayTraceStep(c.Code, "input", Invariant($"{item.Provider}/{item.Source}: {amount}")));
        }

        // S1.75b (R-2057, R-2066): what a tax or contribution base may hold of converted money is a question for the payroll and tax professional, so a converted amount of a
        // component that belongs to any such base (a statutory flag or a tax label in any of its versions) stops the employee, with or without a statutory component to work out:
        // no final result ever carries one into a later year to date.
        foreach (var id in converted.Where(id => components[id].Versions.Any(v => v.TaxTreatment is { Length: > 0 } || v.Flags.Values.Any(on => on))).OrderBy(id => components[id].Code, StringComparer.Ordinal))
        {
            Add(new PayProblem(ConvertedStatutory, components[id].Code));
        }

        foreach (var (id, amount) in amounts)
        {
            var c = components[id];
            var rounded = PayRounding.Line(amount, run.CurrencyDecimals, mode);
            if (rounded != amount)
            {
                trace.Add(new PayTraceStep(c.Code, "rounding", Invariant($"{amount} to {rounded} ({run.RoundingMode}, {run.CurrencyDecimals} places)")));
            }

            if (rounded != 0m)
            {
                var (rate, units) = rateOf.GetValueOrDefault(id);
                lines.Add(new PayLine(id, c.Code, c.Kind, c.PayslipOrder, rounded, units, rate, false));
            }
        }

        foreach (var ((id, period), amount) in arrears.OrderBy(a => components[a.Key.Id].Code, StringComparer.Ordinal).ThenBy(a => a.Key.Period))
        {
            var c = components[id];
            var rounded = PayRounding.Line(amount, run.CurrencyDecimals, mode);
            if (rounded != amount)
            {
                trace.Add(new PayTraceStep(c.Code, "rounding", Invariant($"arrears from {period:yyyy-MM-dd}: {amount} to {rounded} ({run.RoundingMode}, {run.CurrencyDecimals} places)")));
            }

            if (rounded != 0m)
            {
                lines.Add(new PayLine(id, c.Code, c.Kind, c.PayslipOrder, rounded, null, null, false, period));
            }
        }

        // 5. Statutory components, in order, by their calculator only.
        foreach (var (row, c, version) in statutoryRows)
        {
            var sc = new StatutoryComponent(c.ComponentId, c.Code, c.Kind, version.VersionId, version.Flags, version.TaxTreatment);
            var handlers = calculators.Where(k => k.AppliesTo(sc)).ToList();
            if (handlers.Count != 1)
            {
                Add(new PayProblem(handlers.Count == 0 ? StatutoryCalculatorMissing : StatutoryCalculatorAmbiguous, c.Code));
                continue;
            }

            var calculator = handlers[0];
            var context = new StatutoryContext(
                sc,
                s.Statutory.TryGetValue(calculator.Code, out var frozen) ? frozen : null,
                [.. lines.OrderBy(l => l.PayslipOrder).ThenBy(l => l.Code, StringComparer.Ordinal).ThenBy(l => l.PeriodStart).Select(l => LineFor(l, components[l.ComponentId].Versions.LastOrDefault(v => v.ValidFrom <= last)))],
                inputs,
                s.Employment.EmploymentId,
                run.TaxYear,
                run.PeriodNo,
                run.PeriodStart,
                run.PeriodEnd,
                run.CurrencyCode,
                run.CurrencyDecimals,
                inputsOnly);
            var outcome = calculator.Calculate(context);
            foreach (var step in outcome.Steps)
            {
                trace.Add(new PayTraceStep(c.Code, "statutory:" + calculator.Code, step));
            }

            if (outcome.ProblemKey is { } key || outcome.Amount is not { } statutoryAmount)
            {
                Add(new PayProblem(outcome.ProblemKey ?? StatutoryCalculatorMissing, c.Code));
                continue;
            }

            if (statutoryAmount < 0 && !outcome.Refund)
            {
                Add(new PayProblem(StatutoryNegative, c.Code));
                continue;
            }

            lines.Add(new PayLine(c.ComponentId, c.Code, c.Kind, c.PayslipOrder, PayRounding.Line(statutoryAmount, run.CurrencyDecimals, mode), outcome.Units, outcome.Rate, true));
            foreach (var (name, value) in outcome.Facts ?? new Dictionary<string, decimal>())
            {
                facts[name] = value;
            }
        }

        // 6. S1.82a (CR-201): what was paid early comes off last, from the net that is left, so it never touches a tax or contribution base.
        TakeEarlyReleases();
        return Finish();

        PayCalculation Finish()
        {
            var ordered = lines.OrderBy(l => l.PayslipOrder).ThenBy(l => l.Code, StringComparer.Ordinal).ThenBy(l => l.PeriodStart).ToList();
            decimal Sum(string kind) => ordered.Where(l => l.Kind == kind).Sum(l => l.Amount);
            var gross = Sum("earning");
            var reimbursements = Sum("reimbursement");
            var deductions = Sum("deduction");
            var distinct = problems.Distinct().ToList();
            var offCycle = s.InputsOnly;
            return new PayCalculation(
                distinct.Count == 0, distinct, ordered, gross, reimbursements, deductions, gross + reimbursements - deductions, Sum("employer_contribution"),
                offCycle ? 0m : inputs.GetValueOrDefault(PayInputNames.WorkedDays), offCycle ? 0m : inputs.GetValueOrDefault(PayInputNames.PaidDays), inputs, facts, trace, s.EngineVersion)
            {
                Deferred = deferred,
                EarlyReleases = earlyTaken,
            };
        }

        void Add(PayProblem p) => problems.Add(p);

        // This month's release and the balances carried from earlier months, each as a deduction line of its own (a carried one names the month it was paid early).
        void TakeEarlyReleases()
        {
            var due = s.Inputs.Where(i => i.Provider == EarlySalaryRules.Provider && i.ComponentId is not null && i.Amount is > 0m)
                .OrderBy(i => i.PeriodStart is not null).ThenBy(i => i.PeriodStart).ThenBy(i => i.SourceId).ToList();
            if (due.Count == 0 || inputsOnly)
            {
                return;
            }

            foreach (var id in due.Select(i => i.ComponentId!.Value).Distinct())
            {
                if (!PlainComponent(s, id, last, "deduction") || lines.Any(l => l.ComponentId == id))
                {
                    Add(new PayProblem(EarlyComponent, components.GetValueOrDefault(id)?.Code ?? id.ToString()));
                }
            }

            if (problems.Count > 0)
            {
                return; // the net is not known: the employee is incomplete
            }

            var net = lines.Sum(l => l.Kind switch { "earning" or "reimbursement" => l.Amount, "deduction" => -l.Amount, _ => 0m });
            var gross = lines.Where(l => l.Kind == "earning").Sum(l => l.Amount);
            var amounts = EarlySalaryRules.Take([.. due.Select(i => new EarlyDue(i.SourceId ?? Guid.Empty, i.Amount!.Value, i.PeriodStart is not null))], net, gross, loansTaken,
                s.RecoveryCapPercent, run.CurrencyDecimals);
            for (var i = 0; i < due.Count; i++)
            {
                var item = due[i];
                var c = components[item.ComponentId!.Value];
                var entry = new EarlyTaken(item.SourceId ?? Guid.Empty, item.PeriodStart, item.Amount!.Value, amounts[i]);
                earlyTaken.Add(entry);
                trace.Add(new PayTraceStep(c.Code, "early_release", Invariant(
                    $"already paid early{(item.PeriodStart is { } of ? $" for the period from {of:yyyy-MM-dd}" : string.Empty)}: balance {entry.Balance}, taken {entry.Taken}, carried forward {entry.CarriedForward} (net before {net}, cap {(item.PeriodStart is null || s.RecoveryCapPercent is null ? "none" : Invariant($"{s.RecoveryCapPercent}% of {gross} less loans {loansTaken}"))})")));
                if (entry.Taken > 0m)
                {
                    lines.Add(new PayLine(c.ComponentId, c.Code, c.Kind, c.PayslipOrder, entry.Taken, null, null, false, item.PeriodStart));
                }
            }
        }

        // S1.75b (R-2065): the frozen rate of a compensation row in another currency; null for the run's own currency and when no rate was frozen.
        SnapshotRate? FxOf(SnapshotCompensation comp) =>
            comp.CurrencyCode == run.CurrencyCode ? null : s.Rates?.FirstOrDefault(r => r.FromCurrency == comp.CurrencyCode);

        // The values of the segment, worked out in the compensation's own currency, become values in the run's currency (four places); pro-rata, inputs and the rounding to
        // the currency's unit follow as for everybody.
        void Convert(Segment seg, SnapshotRate fx)
        {
            foreach (var (id, value) in seg.Full.OrderBy(f => components[f.Key].Code, StringComparer.Ordinal).ToList())
            {
                if (seg.Versions[id].Method is "per_day" or "per_hour" && rateOf.TryGetValue(id, out var shown) && shown.Rate is { } unitRate)
                {
                    rateOf[id] = (PayRounding.Internal(unitRate * fx.Rate), shown.Units);
                }

                if (value == 0m)
                {
                    continue;
                }

                var inRun = PayRounding.Internal(value * fx.Rate);
                seg.Full[id] = inRun;
                converted.Add(id);
                trace.Add(new PayTraceStep(components[id].Code, "conversion", Invariant($"{fx.FromCurrency} {value} x {fx.Rate} ({fx.RateDate:yyyy-MM-dd}, rate {fx.RateId}) = {run.CurrencyCode} {inRun}")));
            }
        }

        // S1.62b: a pass-through employee (a held_release run) is paid each input as it stands, one line per input: an amount a locked run worked out, never recalculated,
        // never rounded again (a held net is already in the currency's unit), and never given to a statutory calculator.
        void PassOn()
        {
            trace.Add(new PayTraceStep(null, "scope", "pass-through: amounts worked out by a locked run are paid unchanged; no recurring pay, no statutory component"));
            foreach (var item in s.Inputs.Where(i => i.ComponentId is not null).OrderBy(i => i.Provider, StringComparer.Ordinal).ThenBy(i => i.SourceId))
            {
                var id = item.ComponentId!.Value;
                if (!components.TryGetValue(id, out var c) || c.Versions.LastOrDefault(v => v.ValidFrom <= run.PeriodEnd) is not { } version || version.ValidTo is { } to && to <= run.PeriodStart)
                {
                    Add(new PayProblem(ComponentIncomplete, components.GetValueOrDefault(id)?.Code ?? id.ToString()));
                    continue;
                }

                if (version.IsStatutory)
                {
                    Add(new PayProblem(InputOnStatutory, c.Code));
                    continue;
                }

                if (version.Flags.Values.Any(on => on))
                {
                    // R-736, review S1.62 finding 6: a released salary stays out of every base, so the paying component sets no flag in the version paid (a version
                    // added after the run was made is checked here too).
                    Add(new PayProblem(PassThroughFlagged, c.Code));
                    continue;
                }

                if (item.Amount is not { } amount || PayRounding.Line(amount, run.CurrencyDecimals, mode) != amount)
                {
                    Add(new PayProblem(InputRateMissing, c.Code)); // a pass-through amount is a finished amount in the currency's unit
                    continue;
                }

                trace.Add(new PayTraceStep(c.Code, "pass_through", Invariant($"{item.Provider}/{item.Source} {item.SourceId}: {amount}{(item.PeriodStart is { } of ? $" of the period from {of:yyyy-MM-dd}" : string.Empty)}")));
                if (amount != 0m)
                {
                    lines.Add(new PayLine(id, c.Code, c.Kind, c.PayslipOrder, amount, null, null, false, item.PeriodStart)); // the line names the held period
                }
            }
        }

        // A line as a statutory calculator sees it: the flags and the irregular kind of the component version in force on the period's last day (S1.36b), and the
        // first day of the earlier period of an arrears line (S1.39a: StatutoryLine version 2's PeriodStart).
        static StatutoryLine LineFor(PayLine l, SnapshotVersion? v) =>
            new(l.ComponentId, l.Code, l.Kind, l.Amount, v?.Flags ?? new Dictionary<string, bool>(), string.IsNullOrEmpty(v?.TaxTreatment) ? null : v.TaxTreatment, l.PeriodStart);

        decimal? RateFor(Guid id)
        {
            if (lastWithPay is null)
            {
                return null; // an off-cycle employee without a compensation row: a units input needs an amount (S1.39b)
            }

            var comp = lastWithPay.Compensation!;
            var line = comp.Lines.FirstOrDefault(l => l.ComponentId == id);
            var row = s.StructureRows.FirstOrDefault(r => r.StructureId == comp.StructureId && r.ComponentId == id && InForce(r.ValidFrom, r.ValidTo, lastWithPay.Ref));
            var own = line?.Amount ?? row?.DefaultAmount;
            if (own is null || comp.CurrencyCode == run.CurrencyCode)
            {
                return own;
            }

            // S1.75b: the rate per unit is agreed in another currency; without a frozen rate the units are never paid as if it were the run's.
            if (FxOf(comp) is not { } fx)
            {
                Add(new PayProblem(CurrencyRateMissing, comp.CurrencyCode));
                return null;
            }

            converted.Add(id);
            return PayRounding.Internal(own.Value * fx.Rate);
        }

        decimal? Method(Segment seg, SnapshotComponent c, SnapshotVersion v, SnapshotStructureRow row, SnapshotCompensationLine? line)
        {
            var amount = line?.Amount ?? row.DefaultAmount;
            var percent = line?.Percent ?? row.DefaultPercent;
            decimal? value;
            string text;
            switch (v.Method)
            {
                case "fixed":
                    value = amount ?? 0m;
                    text = Invariant($"fixed {value}");
                    break;
                case "percent_of":
                    decimal bases = 0m;
                    foreach (var b in v.Bases)
                    {
                        if (seg.Versions.TryGetValue(b, out var bv) && bv.IsStatutory)
                        {
                            Add(new PayProblem(UsesStatutory, c.Code));
                        }

                        bases += seg.Full.GetValueOrDefault(b);
                    }

                    value = PayRounding.Internal(PayRounding.Internal((percent ?? 0m) * bases) / 100m);
                    text = Invariant($"{percent ?? 0m}% of {bases} = {value}");
                    break;
                case "formula":
                    var (tree, formulaProblems) = FormulaLanguage.Parse(v.Formula);
                    if (tree is null)
                    {
                        Add(new PayProblem(FormulaInvalid, c.Code));
                        trace.Add(new PayTraceStep(c.Code, "formula", string.Join(", ", formulaProblems.Select(p => p.ErrorKey))));
                        return null;
                    }

                    var steps = new List<string>();
                    try
                    {
                        value = FormulaLanguage.Evaluate(
                            tree,
                            code =>
                            {
                                var other = s.Components.FirstOrDefault(x => x.Code == code);
                                if (other is not null && seg.Versions.TryGetValue(other.ComponentId, out var ov) && ov.IsStatutory)
                                {
                                    Add(new PayProblem(UsesStatutory, c.Code));
                                }

                                return other is null ? 0m : seg.Full.GetValueOrDefault(other.ComponentId);
                            },
                            name => inputs.TryGetValue(name, out var iv) ? iv : throw new FormulaEvaluationException(InputUnknown),
                            mode,
                            steps);
                    }
                    catch (FormulaEvaluationException e)
                    {
                        Add(new PayProblem(e.ErrorKey == InputUnknown ? InputUnknown : FormulaInvalid, c.Code));
                        trace.Add(new PayTraceStep(c.Code, "formula", e.ErrorKey));
                        return null;
                    }

                    text = v.Formula + ": " + string.Join("; ", steps) + Invariant($" = {value}");
                    break;
                case "table_lookup":
                    var table = s.Tables.FirstOrDefault(t => t.Code == v.TableCode);
                    if (table is null)
                    {
                        Add(new PayProblem(TableMissing, c.Code));
                        return null;
                    }

                    if (table.Rows.Any(r => r.Key is not null))
                    {
                        Add(new PayProblem(TableNeedsCalculator, c.Code));
                        return null;
                    }

                    var earnings = seg.Full.Where(kv => components[kv.Key].Kind == "earning").Sum(kv => kv.Value);
                    var bracket = table.Rows.OrderBy(r => r.Seq).FirstOrDefault(r => (r.Lower is null || earnings >= r.Lower) && (r.Upper is null || earnings < r.Upper));
                    if (bracket is null)
                    {
                        Add(new PayProblem(TableRowMissing, c.Code));
                        return null;
                    }

                    value = PayRounding.Internal((bracket.FixedAmount ?? 0m) + PayRounding.Internal((bracket.Rate ?? 0m) * (earnings - (bracket.Lower ?? 0m))));
                    text = Invariant($"table {table.Code} row {bracket.Seq} for {earnings}: {bracket.FixedAmount ?? 0m} + {bracket.Rate ?? 0m} x ({earnings} - {bracket.Lower ?? 0m}) = {value}");
                    break;
                case "per_day":
                    // The paid days of this segment at this segment's rate, so a rate change inside the period pays each day at its own rate
                    // (review S1.35a finding 1); the segments' values are added, never pro-rated again.
                    var segmentPaid = Days(seg.Start, seg.End).Where(employed.Contains).Sum(d => 1m - unpaid.GetValueOrDefault(d));
                    value = PayRounding.Internal((amount ?? 0m) * segmentPaid);
                    rateOf[c.ComponentId] = (amount, inputs[PayInputNames.PaidDays]);
                    text = Invariant($"{amount ?? 0m} x paid days of the segment {segmentPaid} = {value}");
                    break;
                case "per_hour":
                    value = PayRounding.Internal((amount ?? 0m) * inputs[PayInputNames.WorkedHours]);
                    rateOf[c.ComponentId] = (amount, inputs[PayInputNames.WorkedHours]);
                    text = Invariant($"{amount ?? 0m} x $worked_hours {inputs[PayInputNames.WorkedHours]} = {value}");
                    break;
                case "attendance_linked":
                    var working = inputs[PayInputNames.WorkingDays];
                    value = working == 0m ? 0m : PayRounding.Internal(PayRounding.Internal((amount ?? 0m) * inputs[PayInputNames.WorkedDays]) / working);
                    text = Invariant($"{amount ?? 0m} x $worked_days {inputs[PayInputNames.WorkedDays]} / $working_days {working} = {value}");
                    break;
                case "manual":
                    value = 0m;
                    text = "manual: inputs only";
                    break;
                default:
                    Add(new PayProblem(ComponentIncomplete, c.Code));
                    return null;
            }

            trace.Add(new PayTraceStep(c.Code, "method", Invariant($"{seg.Start:yyyy-MM-dd}..{seg.End:yyyy-MM-dd} {v.Method} (version {v.VersionId}): {text}")));
            return value;
        }

        decimal ProRata(SnapshotComponent c, SnapshotVersion version, Guid id)
        {
            // A value already counted in days or hours is never cut again by a pro-rata rule (review S1.35a finding 1); a version saved before
            // the component service refused the combination makes the employee incomplete rather than paid twice short.
            if (ComponentRules.ProRataProblem(version.Method, version.ProRataRule, version.Formula) is not null)
            {
                Add(new PayProblem(ProRataNotApplicable, c.Code));
                return 0m;
            }

            if (version.Method == "per_day")
            {
                var paid = segments.Sum(g => g.Full.GetValueOrDefault(id));
                trace.Add(new PayTraceStep(c.Code, "pro_rata", Invariant($"per day, the segments added: {paid}")));
                return paid;
            }

            if (version.ProRataRule is "none" or null)
            {
                var full = lastWithPay!.Full.GetValueOrDefault(id);
                trace.Add(new PayTraceStep(c.Code, "pro_rata", Invariant($"none: {full}")));
                return full;
            }

            var (divisorOf, count) = version.ProRataRule switch
            {
                "calendar_days" => ((int?)null, "calendar_days"),
                "working_days" => (null, "working_days"),
                "fixed_30" => (30, "calendar_days"),
                _ => (version.ProRataDivisor, version.ProRataCount ?? "calendar_days"),
            };
            bool Counted(DateOnly d) => count == "calendar_days" || !nonWorking.Contains(d);
            var kp = periodDays.Count(Counted);
            var divisor = divisorOf ?? kp;
            if (kp == 0 || divisor <= 0)
            {
                Add(new PayProblem(NoCountedDays, c.Code));
                return 0m;
            }

            decimal total = 0m;
            decimal fullTotal = 0m;
            var parts = new List<string>();
            // The days-employed form serves the 30-day rule always and a custom divisor below the period's count of days (review 2 of S1.35b, finding 2): there
            // a deduction of one divisor-day per missing day would cost more than the period has to give and pay a short employment nothing for days worked.
            // A custom divisor at or above the period's count keeps S1.35a's deduction form (review S1.35b finding 2, option B). Both are recommendations
            // pre-approved under CR-083 (CR-093 S1.35b detail g); a payroll practitioner confirms them before go-live (R-175).
            if (version.ProRataRule == "fixed_30" || (divisorOf is not null && divisor < kp))
            {
                // amount / divisor x min(divisor, employed days), a whole period employed paying the full amount; each unpaid leave day costs amount / divisor
                // (R-175, CR-093 S1.35b detail a). Segments share the paid days by their employed days, so a whole period stays exact after a mid-month change.
                // When no employed day is paid the amount is 0; otherwise the formula, floored at 0 below (review S1.35b finding 4).
                var employedCounted = periodDays.Count(d => Counted(d) && employed.Contains(d));
                var basis = employedCounted == kp ? divisor : Math.Min(divisor, employedCounted);
                var paidAll = employedCounted - periodDays.Where(d => Counted(d) && employed.Contains(d)).Sum(d => unpaid.GetValueOrDefault(d));
                foreach (var seg in segments)
                {
                    var full = seg.Full.GetValueOrDefault(id);
                    var days = Days(seg.Start, seg.End).Where(d => Counted(d) && employed.Contains(d)).ToList();
                    var es = days.Count;
                    var unpaidDays = days.Sum(d => unpaid.GetValueOrDefault(d));
                    var part = employedCounted == 0 || paidAll <= 0m ? 0m : PayRounding.Internal(full * ((es * (decimal)basis) - (unpaidDays * employedCounted)) / (divisor * (decimal)employedCounted));
                    total += part;
                    fullTotal += full;
                    parts.Add(paidAll <= 0m
                        ? Invariant($"{seg.Start:yyyy-MM-dd}..{seg.End:yyyy-MM-dd}: no day paid = 0")
                        : Invariant($"{seg.Start:yyyy-MM-dd}..{seg.End:yyyy-MM-dd}: {full} x ({es} x {basis} - {unpaidDays} x {employedCounted}) / ({divisor} x {employedCounted}) = {part}"));
                }
            }
            else
            {
                // Calendar days, working days and a custom divisor at or above the period's count deduct the missing days (not employed, or unpaid leave): each
                // costs one divisor-day, and a whole period pays in full (S1.35a's computation). For calendar and working days the divisor is the period's own
                // count, so the trace shows the shorter amount x (days - missing) / days (review 2 of S1.35b, finding 9); the amount is computed the same way.
                foreach (var seg in segments)
                {
                    var full = seg.Full.GetValueOrDefault(id);
                    var days = Days(seg.Start, seg.End).Where(Counted).ToList();
                    var ks = days.Count;
                    var missing = days.Sum(d => employed.Contains(d) ? unpaid.GetValueOrDefault(d) : 1m);
                    var numerator = (ks * (decimal)divisor) - (missing * kp);
                    var part = PayRounding.Internal(full * numerator / (kp * (decimal)divisor));
                    total += part;
                    fullTotal += full;
                    parts.Add(divisorOf is null
                        ? Invariant($"{seg.Start:yyyy-MM-dd}..{seg.End:yyyy-MM-dd}: {full} x ({ks} - {missing}) / {kp} = {part}")
                        : Invariant($"{seg.Start:yyyy-MM-dd}..{seg.End:yyyy-MM-dd}: {full} x ({ks} x {divisor} - {missing} x {kp}) / ({kp} x {divisor}) = {part}"));
                }
            }

            if (total < 0m && fullTotal >= 0m)
            {
                parts.Add("below zero: 0");
                total = 0m;
            }

            trace.Add(new PayTraceStep(c.Code, "pro_rata", version.ProRataRule + ": " + string.Join("; ", parts)));
            return total;
        }
    }

    /// <summary>
    /// S1.82a (CR-201, R-2102): an early salary release. The whole period is worked out as a regular run would, by the same steps and the same calculators, from the projected inputs; the agreed share
    /// of its net is the only line of the result. A projection that cannot be worked out makes the employee incomplete with the same reasons.
    /// </summary>
    private static PayCalculation CalculateEarlySalary(PaySnapshot s, SnapshotEarlySalary release, IReadOnlyList<IStatutoryCalculator> calculators)
    {
        var projection = CalculateEmployee(s with { Scope = null, EarlySalary = null }, calculators);
        var problems = projection.Problems.ToList();
        var trace = new List<PayTraceStep>
        {
            new(null, "scope", Invariant(
                $"early salary: facts up to {release.ReleaseDate:yyyy-MM-dd}; projected from {release.ProjectedFrom:yyyy-MM-dd}, {release.AssumedDays.Count} days assumed as the shift plan says; the projected pay, tax and contributions are provisional")),
        };
        trace.AddRange(projection.Trace);
        var lines = new List<PayLine>();
        if (projection.Complete)
        {
            if (!PlainComponent(s, release.PaymentComponentId, s.Run.PeriodEnd, "earning", "reimbursement"))
            {
                problems.Add(new PayProblem(EarlyComponent, s.Components.FirstOrDefault(c => c.ComponentId == release.PaymentComponentId)?.Code ?? release.PaymentComponentId.ToString()));
            }
            else
            {
                var c = s.Components.First(x => x.ComponentId == release.PaymentComponentId);
                var amount = EarlySalaryRules.Share(projection.Net, release.SharePercent, release.CapAmount, s.Run.CurrencyDecimals, PayRounding.Mode(s.Run.RoundingMode));
                trace.Add(new PayTraceStep(c.Code, "early_salary", release.SharePercent is { } share
                    ? Invariant($"{share}% of the projected net {projection.Net} = {amount}")
                    : Invariant($"the projected net {projection.Net} up to {release.CapAmount} = {amount}")));
                if (amount <= 0m)
                {
                    problems.Add(new PayProblem(EarlyNothing, c.Code));
                }
                else
                {
                    lines.Add(new PayLine(c.ComponentId, c.Code, c.Kind, c.PayslipOrder, amount, null, null, false));
                }
            }
        }

        decimal Sum(string kind) => lines.Where(l => l.Kind == kind).Sum(l => l.Amount);
        return new PayCalculation(problems.Count == 0, problems, lines, Sum("earning"), Sum("reimbursement"), 0m, lines.Sum(l => l.Amount), 0m, 0m, 0m, projection.Inputs,
            new SortedDictionary<string, decimal>(StringComparer.Ordinal), trace, s.EngineVersion)
        {
            Projection = projection,
        };
    }

    /// <summary>Whether a component of the snapshot is of one of the kinds, with a version on the day that sets no flag at all, so its line enters no tax, contribution or other base (R-2101).</summary>
    private static bool PlainComponent(PaySnapshot s, Guid id, DateOnly day, params string[] kinds) =>
        s.Components.FirstOrDefault(c => c.ComponentId == id) is { } c && kinds.Contains(c.Kind, StringComparer.Ordinal)
        && c.Versions.LastOrDefault(v => InForce(v.ValidFrom, v.ValidTo, day)) is { } version && !version.Flags.Values.Any(on => on);

    private static bool InForce(DateOnly from, DateOnly? to, DateOnly day) => from <= day && (to is null || to > day);

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            yield return d;
        }
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
