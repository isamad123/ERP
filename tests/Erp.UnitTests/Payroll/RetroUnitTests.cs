using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The retroactive differences of slice S1.39a as pure rules (ruling Q1; FR-HRM-PAY-06, -16, -33, FR-XM-26): the what-if of a locked period from its frozen snapshot with
/// only the changed facts put in place, the difference per component less what earlier adjustments carry (a true-up), and the engine's arrears lines with their period.
/// Every expected value is worked out by hand in the test's comment. TEST ONLY amounts and a test-only statutory calculator; no statutory value (AS-4).
/// </summary>
public sealed class RetroUnitTests
{
    private static readonly DateOnly Start = new(2027, 4, 1); // April 2027: 30 days
    private static readonly DateOnly End = new(2027, 4, 30);
    private static readonly Guid Structure = Guid.CreateVersion7();
    private static readonly Guid Employment = Guid.CreateVersion7();

    private sealed record Stage(PaySnapshot Snapshot, Guid Basic, Guid House, Guid Absence, Guid Overtime, Guid Tax, Guid Note);

    /// <summary>
    /// TEST ONLY: BASIC fixed 100,000 by calendar days, HOUSE 45% of BASIC, ABSENCE a deduction of 1,000 per absent day, OVERTIME 500 per weighted overtime hour, an
    /// informational NOTE of 1, and TEST_TAX worked out by the test calculator (10% of the earnings it is shown).
    /// </summary>
    private static Stage Build(IEnumerable<PayInputItem>? inputs = null, decimal basic = 100_000m)
    {
        var basicId = Guid.CreateVersion7();
        var houseId = Guid.CreateVersion7();
        var absenceId = Guid.CreateVersion7();
        var overtimeId = Guid.CreateVersion7();
        var taxId = Guid.CreateVersion7();
        var noteId = Guid.CreateVersion7();
        SnapshotVersion V(string method, string rule = "none", Guid[]? bases = null, string? formula = null, bool statutory = false) =>
            new(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, formula, bases ?? [], null, rule, null, null,
                statutory ? new Dictionary<string, bool> { ["statutory"] = true } : new Dictionary<string, bool> { ["taxable"] = true }, null);
        var components = new List<SnapshotComponent>
        {
            new(basicId, "BASIC", "earning", 1, [V("fixed", "calendar_days")]),
            new(houseId, "HOUSE", "earning", 2, [V("percent_of", bases: [basicId])]),
            new(absenceId, "ABSENCE", "deduction", 3, [V("formula", formula: "$absent_days * 1000")]),
            new(overtimeId, "OVERTIME", "earning", 4, [V("formula", formula: "$overtime_hours * 500")]),
            new(noteId, "NOTE", "informational", 5, [V("fixed")]),
            new(taxId, "TEST_TAX", "deduction", 9, [V("fixed", statutory: true)]),
        };
        var rows = components.Select(c => new SnapshotStructureRow(Guid.CreateVersion7(), Structure, c.ComponentId, c.PayslipOrder, null, c.Code == "HOUSE" ? 45m : null, false, "PKR", new DateOnly(2026, 1, 1), null)).ToList();
        var lines = new List<SnapshotCompensationLine> { new(basicId, basic, null, null), new(noteId, 1m, null, null) };
        var snapshot = new PaySnapshot(
            "S1.35b.3", // a snapshot frozen by an earlier engine: the what-if reads it with today's engine
            new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 10, Start, End, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Employment, "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(Start, End)]),
            [],
            new SnapshotDays(true, []),
            [new SnapshotCompensation(Guid.CreateVersion7(), Structure, new DateOnly(2026, 1, 1), null, "PKR", lines)],
            rows,
            components,
            [],
            [.. inputs ?? []],
            [],
            new Dictionary<string, JsonElement>());
        return new Stage(snapshot, basicId, houseId, absenceId, overtimeId, taxId, noteId);
    }

    private static readonly IStatutoryCalculator[] Calculators = [new TestTax()];

    private static PayCalculation Calc(PaySnapshot s)
    {
        var calc = PayEngine.Calculate(s, Calculators);
        Assert.True(calc.Complete, string.Join(", ", calc.Problems.Select(p => p.Key + ":" + p.Subject)));
        return calc;
    }

    private static IReadOnlyList<RetroDifference> Differences(Stage s, RetroFacts facts, IReadOnlyDictionary<Guid, decimal>? adjusted = null)
    {
        var (whatIf, problems) = RetroRules.WhatIf(s.Snapshot, facts);
        Assert.Empty(problems);
        return RetroRules.Differences(Calc(RetroRules.Current(s.Snapshot)), Calc(whatIf), adjusted ?? new Dictionary<Guid, decimal>(), whatIf.Components);
    }

    private static RetroFacts Pay(Stage s, params (DateOnly From, DateOnly? To, decimal Basic)[] rows) => RetroFacts.None with
    {
        Compensation = [.. rows.Select(r => new SnapshotCompensation(Guid.CreateVersion7(), Structure, r.From, r.To, "PKR", [new SnapshotCompensationLine(s.Basic, r.Basic, null, null), new SnapshotCompensationLine(s.Note, 1m, null, null)]))],
    };

    [Fact]
    public void G7_FR_HRM_ATT_13_FR_XM_26_a_lateness_deduction_taken_back_or_lowered_is_a_difference_and_every_other_figure_stays()
    {
        // TEST ONLY: LATE is 300 a late day and 2 a minute. The month took two: 600 + 2 x (20 + 30) = 700.
        Guid gone = Guid.CreateVersion7(), lowered = Guid.CreateVersion7();
        IEnumerable<PayInputItem> Items(Guid id, int minutes, int day) =>
        [
            new(Employment, "lateness", "hrm.attendance_penalties", id, PayInputNames.LateDeductions, 1m, Start.AddDays(day)),
            new(Employment, "lateness", "hrm.attendance_penalties", id, PayInputNames.LateDeductionMinutes, minutes, Start.AddDays(day)),
        ];
        var s = Build([.. Items(gone, 20, 4), .. Items(lowered, 30, 5)]);
        var late = Guid.CreateVersion7();
        var version = new SnapshotVersion(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, "formula", "$late_deductions * 300 + $late_deduction_minutes * 2", [], null, "none", null, null, new Dictionary<string, bool>(), null);
        s = s with
        {
            Snapshot = s.Snapshot with
            {
                Components = [.. s.Snapshot.Components, new SnapshotComponent(late, "LATE", "deduction", 6, [version])],
                StructureRows = [.. s.Snapshot.StructureRows, new SnapshotStructureRow(Guid.CreateVersion7(), Structure, late, 6, null, null, false, "PKR", new DateOnly(2026, 1, 1), null)],
            },
        };
        Assert.Empty(Differences(s, RetroFacts.None with { Lateness = new Dictionary<Guid, int>() }));
        var d = Assert.Single(Differences(s, RetroFacts.None with { Lateness = new Dictionary<Guid, int> { [gone] = 0, [lowered] = 10 } }));
        Assert.Equal(("LATE", 700m, 320m, -380m), (d.Code, d.Paid, d.WhatIf, d.Amount)); // 300 + 2 x 10 stays

        // Never more than the run took, whatever the deduction says now; a deduction the run never read adds nothing.
        Assert.Empty(Differences(s, RetroFacts.None with { Lateness = new Dictionary<Guid, int> { [lowered] = 500, [Guid.CreateVersion7()] = 60 } }));
        // Given back once: the difference already carried is not owed again.
        Assert.Empty(Differences(s, RetroFacts.None with { Lateness = new Dictionary<Guid, int> { [gone] = 0, [lowered] = 10 } }, new Dictionary<Guid, decimal> { [late] = -380m }));
    }

    // ------------------------------------------------------------------ what-if of a backdated revision (PAY-06, ruling Q1)

    [Fact]
    public void FR_HRM_PAY_06_Q1_a_backdated_revision_owes_the_difference_of_the_period_worked_out_again_per_component()
    {
        var s = Build();
        // By hand: BASIC 110,000 - 100,000 = 10,000; HOUSE 45% of each: 49,500 - 45,000 = 4,500. TEST_TAX (statutory) is left to the run that pays the arrears,
        // the informational NOTE carries no money, the unchanged ABSENCE and OVERTIME give no difference.
        var d = Differences(s, Pay(s, (new DateOnly(2026, 1, 1), null, 110_000m)));
        Assert.Equal([("BASIC", 100_000m, 110_000m, 10_000m), ("HOUSE", 45_000m, 49_500m, 4_500m)], d.Select(x => (x.Code, x.Paid, x.WhatIf, x.Amount)).ToList());

        // A revision from the 16th of April (a mid-period change): BASIC by calendar days 100,000 x 15/30 + 110,000 x 15/30 = 105,000 (+5,000); HOUSE has no pro-rata
        // rule, so it is the last segment's value, 45% of 110,000 = 49,500 (+4,500), as the engine pays a month's own pay (S1.35a).
        var mid = Differences(s, Pay(s, (new DateOnly(2026, 1, 1), new DateOnly(2027, 4, 16), 100_000m), (new DateOnly(2027, 4, 16), null, 110_000m)));
        Assert.Equal([("BASIC", 5_000m), ("HOUSE", 4_500m)], mid.Select(x => (x.Code, x.Amount)).ToList());

        // The same facts as frozen: nothing is owed (a zero-difference revision writes nothing).
        Assert.Empty(Differences(s, Pay(s, (new DateOnly(2026, 1, 1), null, 100_000m))));
    }

    [Fact]
    public void FR_HRM_PAY_16_Q1_what_earlier_adjustments_carry_is_not_owed_again_so_a_cause_worked_out_twice_gives_nothing_more()
    {
        var s = Build();
        var facts = Pay(s, (new DateOnly(2026, 1, 1), null, 110_000m));
        // Already carried: BASIC 10,000 and HOUSE 4,500 (pending or applied): nothing more.
        Assert.Empty(Differences(s, facts, new Dictionary<Guid, decimal> { [s.Basic] = 10_000m, [s.House] = 4_500m }));
        // Partly carried (an earlier cause gave BASIC 6,000): only the rest is owed; HOUSE in full.
        var rest = Differences(s, facts, new Dictionary<Guid, decimal> { [s.Basic] = 6_000m });
        Assert.Equal([("BASIC", 4_000m, 6_000m), ("HOUSE", 4_500m, 0m)], rest.Select(x => (x.Code, x.Amount, x.Adjusted)).ToList());
        // An adjustment the facts no longer support is taken back: the revision was reversed to 100,000 after 10,000 was carried.
        var back = Differences(s, Pay(s, (new DateOnly(2026, 1, 1), null, 100_000m)), new Dictionary<Guid, decimal> { [s.Basic] = 10_000m, [s.House] = 4_500m });
        Assert.Equal([("BASIC", -10_000m), ("HOUSE", -4_500m)], back.Select(x => (x.Code, x.Amount)).ToList());
    }

    [Fact]
    public void FR_HRM_PAY_06_a_new_structure_of_a_revision_brings_its_rows_and_components_without_replacing_the_frozen_ones()
    {
        var s = Build();
        var bonusId = Guid.CreateVersion7();
        var newStructure = Guid.CreateVersion7();
        var version = s.Snapshot.Components.First(c => c.Code == "BASIC").Versions[0];
        var facts = RetroFacts.None with
        {
            Compensation = [new SnapshotCompensation(Guid.CreateVersion7(), newStructure, new DateOnly(2026, 1, 1), null, "PKR",
                [new SnapshotCompensationLine(s.Basic, 100_000m, null, null), new SnapshotCompensationLine(bonusId, 2_000m, null, null)])],
            StructureRows =
            [
                new SnapshotStructureRow(Guid.CreateVersion7(), newStructure, s.Basic, 1, null, null, false, "PKR", new DateOnly(2026, 1, 1), null),
                new SnapshotStructureRow(Guid.CreateVersion7(), newStructure, bonusId, 2, null, null, false, "PKR", new DateOnly(2026, 1, 1), null),
            ],
            Components = [new SnapshotComponent(bonusId, "ALLOWANCE", "earning", 6, [version with { VersionId = Guid.CreateVersion7(), Method = "fixed", ProRataRule = "none" }])],
        };
        // By hand: the new structure has BASIC and ALLOWANCE only: BASIC unchanged, ALLOWANCE +2,000, HOUSE (not in it) -45,000, NOTE gone (informational: no money).
        var d = Differences(s, facts);
        Assert.Equal([("ALLOWANCE", 2_000m), ("HOUSE", -45_000m)], d.Select(x => (x.Code, x.Amount)).ToList());
    }

    // ------------------------------------------------------------------ what-if of a corrected locked day (FR-XM-26, S1.31 adjustments)

    [Fact]
    public void FR_XM_26_an_absent_day_corrected_to_present_gives_back_its_deduction_and_unpaid_leave_given_back_pays_the_day()
    {
        var absentDay = new DateOnly(2027, 4, 12);
        var leaveDay = new DateOnly(2027, 4, 20);
        var leave = Guid.CreateVersion7();
        var s = Build(
        [
            new PayInputItem(Employment, "attendance", "hrm.attendance_days", null, PayInputNames.AbsentDays, 1m, absentDay),
            new PayInputItem(Employment, "attendance", "hrm.leave_requests", leave, PayInputNames.UnpaidLeaveDays, 1m, leaveDay),
            new PayInputItem(Employment, "attendance", "hrm.attendance_days", null, PayInputNames.WorkedDays, 1m, new DateOnly(2027, 4, 13)),
        ]);
        // As frozen: ABSENCE 1 x 1,000 = 1,000; BASIC by calendar days with one unpaid day: 100,000 x 29/30 = 96,666.67 (HOUSE 45% of the full-period value: 45,000).
        var paid = Calc(RetroRules.Current(s.Snapshot));
        Assert.Equal(1_000m, paid.Lines.Single(l => l.Code == "ABSENCE").Amount);
        Assert.Equal(96_666.67m, paid.Lines.Single(l => l.Code == "BASIC").Amount);

        // The absent day was present (480 minutes); the unpaid leave was cancelled (S1.31 leave_cancellation: unpaid 0).
        var facts = RetroFacts.None with { Days = [new RetroDay(absentDay, "present", 480, 0, 0m), new RetroDay(leaveDay, null, 0, 0, 0m)] };
        var (whatIf, problems) = RetroRules.WhatIf(s.Snapshot, facts);
        Assert.Empty(problems);
        Assert.DoesNotContain(whatIf.Inputs, i => i.Date == absentDay && i.Name == PayInputNames.AbsentDays);
        Assert.Contains(whatIf.Inputs, i => i.Date == absentDay && i.Name == PayInputNames.WorkedDays && i.Value == 1m);
        Assert.Contains(whatIf.Inputs, i => i.Date == absentDay && i.Name == PayInputNames.WorkedHours && i.Value == 8m);
        Assert.DoesNotContain(whatIf.Inputs, i => i.Date == leaveDay);
        Assert.Contains(whatIf.Inputs, i => i.Date == new DateOnly(2027, 4, 13)); // a day no adjustment names stays as frozen

        // By hand: ABSENCE 0 - 1,000 = -1,000 (given back); BASIC 100,000 - 96,666.67 = 3,333.33.
        var d = Differences(s, facts);
        Assert.Equal([("ABSENCE", "deduction", -1_000m), ("BASIC", "earning", 3_333.33m)], d.Select(x => (x.Code, x.Kind, x.Amount)).ToList());
    }

    [Fact]
    public void FR_XM_26_corrected_overtime_is_weighed_by_the_locked_days_rate_or_the_entrys_and_never_guessed()
    {
        var day = new DateOnly(2027, 4, 14);
        var entry = Guid.CreateVersion7();
        var s = Build(
        [
            new PayInputItem(Employment, "overtime", "hrm.overtime_entries", entry, PayInputNames.OvertimeHours, 1.5m, day),
            new PayInputItem(Employment, "overtime", "hrm.overtime_entries", entry, PayInputNames.OvertimeMinutes, 60m, day),
        ]);
        // By hand: frozen 60 minutes x 1.5 = 1.5 weighted hours x 500 = 750; corrected 120 minutes at the locked rate 1.5 = 3 hours x 500 = 1,500: +750.
        var d = Differences(s, RetroFacts.None with { Days = [new RetroDay(day, "present", 600, 120, 0m)] });
        Assert.Equal(750m, d.Single(x => x.Code == "OVERTIME").Amount);

        // A day the lock had no overtime on: the rate of the day's overtime entry (2), else the what-if is refused (no guessed rate).
        var plain = Build();
        var withRate = Differences(plain, RetroFacts.None with { Days = [new RetroDay(day, "present", 600, 90, 0m, 2m)] });
        Assert.Equal(1_500m, withRate.Single(x => x.Code == "OVERTIME").Amount); // 90 minutes x 2 = 3 hours x 500
        var (_, problems) = RetroRules.WhatIf(plain.Snapshot, RetroFacts.None with { Days = [new RetroDay(day, "present", 600, 90, 0m)] });
        Assert.Equal((RetroRules.OvertimeRateUnknown, "2027-04-14"), (Assert.Single(problems).Key, problems[0].Subject));
    }

    [Fact]
    public void FR_HRM_PAY_06_a_backdated_employment_change_replaces_the_days_employed()
    {
        var s = Build();
        // The employee left on the 20th (recorded later): BASIC by calendar days 100,000 x 20/30 = 66,666.67: -33,333.33; HOUSE is a full-period value (unchanged).
        var facts = RetroFacts.None with
        {
            Employment = new SnapshotEmployment(Employment, "permanent", new DateOnly(2026, 1, 1), new DateOnly(2027, 4, 20), [new DateRange(Start, new DateOnly(2027, 4, 20))]),
        };
        Assert.Equal([("BASIC", -33_333.33m)], Differences(s, facts).Select(x => (x.Code, x.Amount)).ToList());
    }

    [Fact]
    public void Q1_the_what_if_reads_a_snapshot_of_an_earlier_engine_with_todays_so_differences_come_from_the_facts_only()
    {
        var s = Build();
        Assert.Contains(PayEngine.Calculate(s.Snapshot, Calculators).Problems, p => p.Key == PayEngine.EngineVersionDiffers);
        Assert.Equal(PayEngine.Version, RetroRules.Current(s.Snapshot).EngineVersion);
        Assert.Equal(PayEngine.Version, RetroRules.WhatIf(s.Snapshot, RetroFacts.None).Snapshot.EngineVersion);
        Assert.Equal(s.Snapshot.Inputs, RetroRules.WhatIf(s.Snapshot, RetroFacts.None).Snapshot.Inputs);
    }

    // ------------------------------------------------------------------ arrears lines in the next run (PAY-16, PAY-33, S1.36b contract)

    [Fact]
    public void FR_HRM_PAY_16_PAY_33_arrears_items_are_lines_of_their_own_per_component_and_period_and_calculators_see_their_period()
    {
        var jan = new DateOnly(2027, 1, 1);
        var feb = new DateOnly(2027, 2, 1);
        var s0 = Build();
        var snap = s0.Snapshot with
        {
            EngineVersion = PayEngine.Version,
            Inputs =
            [
                new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Basic, Amount: 10_000m, PeriodStart: jan),
                new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.House, Amount: 4_500m, PeriodStart: jan),
                new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Basic, Amount: 6_000m, PeriodStart: feb),
                new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Basic, Amount: 4_000m, PeriodStart: feb),
                new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Absence, Amount: -1_000m, PeriodStart: feb),
            ],
        };
        var calc = Calc(snap);
        // By hand: April's own BASIC 100,000 and HOUSE 45,000 stay one line each; January BASIC 10,000 and HOUSE 4,500; February BASIC 6,000 + 4,000 = 10,000 in one line;
        // February ABSENCE -1,000 (a deduction given back). Gross 100,000 + 45,000 + 10,000 + 4,500 + 10,000 = 169,500; deductions TEST_TAX + ABSENCE.
        var lines = calc.Lines.Select(l => (l.Code, l.PeriodStart, l.Amount)).ToList();
        Assert.Contains(("BASIC", (DateOnly?)null, 100_000m), lines);
        Assert.Contains(("BASIC", (DateOnly?)jan, 10_000m), lines);
        Assert.Contains(("BASIC", (DateOnly?)feb, 10_000m), lines);
        Assert.Contains(("HOUSE", (DateOnly?)null, 45_000m), lines);
        Assert.Contains(("HOUSE", (DateOnly?)jan, 4_500m), lines);
        Assert.Contains(("ABSENCE", (DateOnly?)feb, -1_000m), lines);
        Assert.Equal(169_500m, calc.Gross);
        Assert.Equal(["BASIC", "BASIC", "BASIC"], calc.Lines.Where(l => l.Code == "BASIC").Select(l => l.Code).ToList());
        Assert.Equal([null, jan, feb], calc.Lines.Where(l => l.Code == "BASIC").Select(l => l.PeriodStart).ToList()); // ordered by period within the component

        // The statutory calculator saw each arrears line with its period (StatutoryLine version 2, S1.36b): TEST_TAX 10% of the earnings shown = 16,950.
        Assert.Equal(16_950m, calc.Lines.Single(l => l.Code == "TEST_TAX").Amount);
        Assert.Contains(calc.Trace, t => t.Component == "TEST_TAX" && t.Text.Contains("arrears from 2027-01-01: 14500", StringComparison.Ordinal));

        // The trace keeps the period of an arrears line only (other lines' hashes are as before).
        var trace = JsonDocument.Parse(PayTraceDocument.Build(snap, calc, new byte[32]));
        var traced = trace.RootElement.GetProperty("result").GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(4, traced.Count(l => l.TryGetProperty("periodStart", out _)));
        Assert.Equal("2027-01-01", traced.First(l => l.GetProperty("code").GetString() == "HOUSE" && l.TryGetProperty("periodStart", out _)).GetProperty("periodStart").GetString());
    }

    [Fact]
    public void FR_HRM_PAY_16_an_arrears_item_on_a_statutory_component_is_refused_and_differences_never_include_statutory_arrears_or_informational_lines()
    {
        var s0 = Build();
        var refused = PayEngine.Calculate(s0.Snapshot with
        {
            EngineVersion = PayEngine.Version,
            Inputs = [new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Tax, Amount: 500m, PeriodStart: new DateOnly(2027, 1, 1))],
        }, Calculators);
        Assert.Contains(refused.Problems, p => p.Key == PayEngine.InputOnStatutory && p.Subject == "TEST_TAX");

        // An arrears line already in the original result (paid then for an earlier period) is not this period's pay: not compared.
        var withArrears = s0.Snapshot with
        {
            Inputs = [new PayInputItem(Employment, RetroCodes.Provider, RetroCodes.Source, Guid.CreateVersion7(), ComponentId: s0.Basic, Amount: 7_000m, PeriodStart: new DateOnly(2027, 1, 1))],
        };
        var s = s0 with { Snapshot = withArrears };
        var d = Differences(s, Pay(s, (new DateOnly(2026, 1, 1), null, 110_000m)));
        Assert.Equal([("BASIC", 100_000m, 110_000m), ("HOUSE", 45_000m, 49_500m)], d.Select(x => (x.Code, x.Paid, x.WhatIf)).ToList());
        Assert.DoesNotContain(d, x => x.Code is "TEST_TAX" or "NOTE");
    }

    [Fact]
    public void FR_HRM_PAY_16_every_retro_key_and_the_lock_refusal_have_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        string[] lockKeys = ["errors.hrm.pay.run.retro_changed", "errors.hrm.pay.retro.from_required", "errors.hrm.pay.retro.company_required"];
        Assert.All([.. RetroRules.ProblemKeys, .. RetroService.Keys, .. lockKeys], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
        Assert.Equal(["hrm.attendance_adjustments", "hrm.compensation_assignments", "hrm.employment_events", "hrm.pay_runs", "hrm.retro_calculate"], RetroRules.Causes.All.Order(StringComparer.Ordinal).ToList());
    }

    /// <summary>A test-only calculator: 10% of the earnings it is shown, with each arrears line named in its steps. Not a statutory rule of any country.</summary>
    private sealed class TestTax : IStatutoryCalculator
    {
        public string Code => "test_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("statutory");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context)
        {
            var earnings = context.Lines.Where(l => l.Kind == "earning").ToList();
            var steps = earnings.Where(l => l.PeriodStart is not null).GroupBy(l => l.PeriodStart!.Value).OrderBy(g => g.Key)
                .Select(g => $"arrears from {g.Key:yyyy-MM-dd}: {g.Sum(l => l.Amount).ToString(System.Globalization.CultureInfo.InvariantCulture)}").ToList();
            return new StatutoryOutcome(PayRounding.Internal(earnings.Sum(l => l.Amount) * 0.1m), null, steps);
        }
    }
}
