using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Off-cycle pay of slice S1.39b as pure rules (Build items 6 and 7; FR-HRM-PAY-08, -15, ruling Q4): an employee of a bonus, advance or correction run is paid only the run's
/// own inputs, never the period's recurring pay; the tax and contribution calculators work out only what stands without the period's pay and stop the employee otherwise
/// (AS-4); a bonus amount from its policy's basis. Every expected value is worked out by hand in the test's comment.
/// <para><b>Every table, rule and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>TEST_*</c>); none says how any law taxes a bonus or counts it
/// in a contribution (AS-4, R-002, R-445, R-446).</para>
/// </summary>
public sealed class OffCycleUnitTests
{
    private static readonly DateOnly Start = new(2027, 4, 1);
    private static readonly DateOnly End = new(2027, 4, 30);
    private static readonly Guid Structure = Guid.CreateVersion7();

    private sealed record Stage(PaySnapshot Snapshot, Guid Basic, Guid Bonus, Guid Tax);

    /// <summary>TEST ONLY: BASIC fixed 100,000 by calendar days, BONUS a manual earning, TEST_TAX worked out by the test calculator (10% of the earnings it is shown).</summary>
    private static Stage Build(bool inputsOnly, decimal bonus, bool withCompensation = true)
    {
        var basicId = Guid.CreateVersion7();
        var bonusId = Guid.CreateVersion7();
        var taxId = Guid.CreateVersion7();
        SnapshotVersion V(string method, string rule = "none", bool statutory = false) =>
            new(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, null, [], null, rule, null, null,
                statutory ? new Dictionary<string, bool> { ["statutory"] = true } : new Dictionary<string, bool> { ["taxable"] = true }, null);
        var components = new List<SnapshotComponent>
        {
            new(basicId, "BASIC", "earning", 1, [V("fixed", "calendar_days")]),
            new(bonusId, "BONUS", "earning", 2, [V("manual")]),
            new(taxId, "TEST_TAX", "deduction", 9, [V("fixed", statutory: true)]),
        };
        var rows = components.Where(c => c.Code != "BONUS").Select(c => new SnapshotStructureRow(Guid.CreateVersion7(), Structure, c.ComponentId, c.PayslipOrder, null, null, false, "PKR", new DateOnly(2026, 1, 1), null)).ToList();
        var snapshot = new PaySnapshot(
            PayEngine.Version,
            new SnapshotRun(Guid.CreateVersion7(), inputsOnly ? "bonus" : "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 10, Start, End, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Guid.CreateVersion7(), "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(Start, End)]),
            [],
            new SnapshotDays(true, []),
            withCompensation ? [new SnapshotCompensation(Guid.CreateVersion7(), Structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(basicId, 100_000m, null, null)])] : [],
            rows,
            components,
            [],
            [new PayInputItem(Guid.Empty, "pay_inputs", "bonus", Guid.CreateVersion7(), ComponentId: bonusId, Amount: bonus)],
            [],
            new Dictionary<string, JsonElement>()) { Scope = inputsOnly ? PayMemberScopes.Inputs : null };
        return new Stage(snapshot, basicId, bonusId, taxId);
    }

    [Fact]
    public void FR_HRM_PAY_15_Q4_an_off_cycle_employee_is_paid_only_the_runs_own_inputs_and_the_calculator_is_told()
    {
        var calculator = new TestTax();
        // By hand, bonus run: BONUS 50,000 only (no BASIC); TEST_TAX 10% of 50,000 = 5,000; net 45,000; worked and paid days 0 (no period is paid).
        var bonusRun = PayEngine.Calculate(Build(inputsOnly: true, 50_000m).Snapshot, [calculator]);
        Assert.True(bonusRun.Complete, string.Join(", ", bonusRun.Problems.Select(p => p.Key)));
        Assert.Equal([("BONUS", 50_000m), ("TEST_TAX", 5_000m)], bonusRun.Lines.Select(l => (l.Code, l.Amount)).ToList());
        Assert.Equal((50_000m, 5_000m, 45_000m, 0m, 0m), (bonusRun.Gross, bonusRun.Deductions, bonusRun.Net, bonusRun.WorkedDays, bonusRun.PaidDays));
        Assert.True(calculator.SawOffCycle);
        Assert.Contains(bonusRun.Trace, t => t.Step == "scope");

        // The same snapshot paid in full (a regular run): BASIC 100,000 + BONUS 50,000, TEST_TAX 15,000, and the calculator is not told off-cycle.
        var regular = new TestTax();
        var full = PayEngine.Calculate(Build(inputsOnly: false, 50_000m).Snapshot, [regular]);
        Assert.Equal([("BASIC", 100_000m), ("BONUS", 50_000m), ("TEST_TAX", 15_000m)], full.Lines.Select(l => (l.Code, l.Amount)).ToList());
        Assert.False(regular.SawOffCycle);

        // An off-cycle employee with no compensation row is still paid the run's inputs (an advance to a person whose pay is not set up yet); a full one is incomplete.
        var none = PayEngine.Calculate(Build(inputsOnly: true, 20_000m, withCompensation: false).Snapshot, [calculator]);
        Assert.True(none.Complete);
        Assert.Equal([("BONUS", 20_000m)], none.Lines.Select(l => (l.Code, l.Amount)).ToList());
        Assert.Contains(PayEngine.Calculate(Build(inputsOnly: false, 20_000m, withCompensation: false).Snapshot, [calculator]).Problems, p => p.Key == PayEngine.NoCompensation);
    }

    [Fact]
    public void FR_HRM_PAY_15_the_scope_is_not_written_for_an_employee_paid_in_full_so_regular_snapshots_keep_their_stored_form()
    {
        var full = Build(inputsOnly: false, 1m).Snapshot;
        var canonical = System.Text.Encoding.UTF8.GetString(PaySnapshotCodec.Canonical(full));
        Assert.DoesNotContain("\"scope\"", canonical, StringComparison.Ordinal);
        var off = System.Text.Encoding.UTF8.GetString(PaySnapshotCodec.Canonical(Build(inputsOnly: true, 1m).Snapshot));
        Assert.Contains("\"scope\":\"inputs\"", off, StringComparison.Ordinal);
        Assert.True(PaySnapshotCodec.Read(PaySnapshotCodec.Canonical(Build(inputsOnly: true, 1m).Snapshot)).InputsOnly);
    }

    // ------------------------------------------------------------------ income tax of an off-cycle run (R-410, R-445; AS-4)

    // TEST ONLY, fictional: 0 up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess.
    private static readonly SnapshotTable TestSlab = new("test.slab", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "slab",
    [
        new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 600_000m, 1_200_000m, 0m, 0.05m, null),
        new SnapshotTableRow(3, 1_200_000m, null, 30_000m, 0.15m, null),
    ]);

    // TEST ONLY, fictional rate table: 10%.
    private static readonly SnapshotTable TestRate = new("test.irregular_rate", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "rate", [new SnapshotTableRow(1, null, null, null, 0.10m, null)]);

    private static TaxRule Rule(string bonusTreatment) =>
        new(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], [], [], TaxProjection.RemainingMonthsEqual, [], new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            new TaxIrregularRule([new TaxIrregularKind("test_bonus", bonusTreatment, bonusTreatment == TaxIrregular.SeparateRate ? "test.irregular_rate" : null)], new TaxIrregularTreatment(TaxIrregular.InMonth, null)));

    private static TaxFrozen Frozen(TaxRule rule, decimal earlierTaxable, decimal earlierTax) =>
        new(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 9, 3, null,
            [new TaxYearToDateLine("earning", ["taxable"], earlierTaxable), new TaxYearToDateLine("deduction", ["income_tax", "statutory"], earlierTax)], 0m, 0m, [], [TestSlab, TestRate]);

    private static StatutoryLine Bonus(decimal amount, string? kind = "test_bonus") => new(Guid.CreateVersion7(), "BONUS", "earning", amount, new Dictionary<string, bool> { ["taxable"] = true }, kind);

    [Fact]
    public void FR_HRM_PAY_08_R_445_an_off_cycle_bonus_taxed_at_a_separate_rate_takes_only_that_tax_and_leaves_the_slab_share_to_the_regular_run()
    {
        // By hand: three earlier months of 100,000 (300,000 taxable, 0 deducted). Bonus run: BONUS 80,000 at the fictional separate rate 10% = 8,000; no slab share is
        // taken here (the regular run's); the year to date grows by the bonus only: taxable 300,000 + 80,000 = 380,000, tax 0 + 8,000.
        var outcome = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.SeparateRate), 300_000m, 0m), [Bonus(80_000m)], new DateOnly(2027, 10, 1), offCycle: true);
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(8_000m, outcome.Amount);
        Assert.Equal(380_000m, outcome.Facts[TaxCalculation.TaxableIncomeYtd]);
        Assert.Equal(8_000m, outcome.Facts[TaxCalculation.TaxYtd]);
        Assert.Equal(80_000m, outcome.Facts[TaxCalculation.SeparateTaxedIncome]);

        // Exempt: no tax at all; the year to date counts nothing taxable for it.
        var exempt = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.Exempt), 300_000m, 0m), [Bonus(80_000m)], new DateOnly(2027, 10, 1), offCycle: true);
        Assert.Equal(0m, exempt.Amount);
        Assert.Equal(300_000m, exempt.Facts[TaxCalculation.TaxableIncomeYtd]);
    }

    [Theory]
    [InlineData(TaxIrregular.InMonth)]
    [InlineData(TaxIrregular.Averaged)]
    [InlineData(TaxIrregular.Regular)]
    public void FR_HRM_PAY_08_R_445_an_off_cycle_payment_whose_treatment_needs_the_months_pay_stops_the_employee_never_guessed(string treatment)
    {
        var outcome = TaxCalculation.Calculate(Frozen(Rule(treatment), 300_000m, 0m), [Bonus(80_000m)], new DateOnly(2027, 10, 1), offCycle: true);
        Assert.Equal(TaxCalculation.OffCycleTreatment, outcome.Problem);
        Assert.Null(outcome.Amount);

        // The same bonus with the regular run is worked out as before (S1.36b).
        Assert.Null(TaxCalculation.Calculate(Frozen(Rule(treatment), 300_000m, 0m), [Bonus(80_000m)], new DateOnly(2027, 10, 1)).Problem);
    }

    // ------------------------------------------------------------------ bonus batches (FR-HRM-PAY-08)

    private static BonusPolicy Policy(string basis, decimal? amount = null, decimal? percent = null, decimal? multiple = null, int? minService = null) =>
        new("annual", "TEST_BONUS", basis, amount, percent, multiple, basis == BonusPolicy.FixedAmount ? null : "BASIC", minService, null, BonusPolicy.OffCycle);

    [Fact]
    public void FR_HRM_PAY_08_a_bonus_is_its_policys_fixed_amount_or_a_percent_or_multiple_of_the_basis_component_on_the_day_rounded_to_the_currency()
    {
        var id = Guid.CreateVersion7();
        var joined = new DateOnly(2026, 1, 15);
        var day = new DateOnly(2027, 3, 31);
        // By hand: fixed 25,000; 50% of BASIC 80,000 = 40,000; 1.5 x 80,000 = 120,000; 33.333% of 1,000 = 333.33 (rounded to 2 places half away from zero).
        Assert.Equal(25_000m, BonusRules.Line(id, Policy(BonusPolicy.FixedAmount, amount: 25_000m), joined, day, null, false, 2, PayRounding.HalfAwayFromZero).Amount);
        Assert.Equal(40_000m, BonusRules.Line(id, Policy(BonusPolicy.PercentOfComponent, percent: 50m), joined, day, 80_000m, false, 2, PayRounding.HalfAwayFromZero).Amount);
        Assert.Equal(120_000m, BonusRules.Line(id, Policy(BonusPolicy.MultipleOfComponent, multiple: 1.5m), joined, day, 80_000m, false, 2, PayRounding.HalfAwayFromZero).Amount);
        Assert.Equal(333.33m, BonusRules.Line(id, Policy(BonusPolicy.PercentOfComponent, percent: 33.333m), joined, day, 1_000m, false, 2, PayRounding.HalfAwayFromZero).Amount);

        // Service: 14 whole months from 15 January 2026 to 31 March 2027 (the 15th of March 2027 is the 14th month); 15 needed: left out with the reason.
        Assert.Equal(14, BonusRules.ServiceMonths(joined, day));
        Assert.Equal(13, BonusRules.ServiceMonths(joined, new DateOnly(2027, 3, 14)));
        Assert.Equal(BonusRules.ServiceShort, BonusRules.Line(id, Policy(BonusPolicy.FixedAmount, amount: 1m, minService: 15), joined, day, null, false, 2, PayRounding.HalfAwayFromZero).Problem);
        // A basis the pay does not have, or a percent of other pay, is never guessed.
        Assert.Equal(BonusRules.NoCompensation, BonusRules.Line(id, Policy(BonusPolicy.PercentOfComponent, percent: 10m), joined, day, null, false, 2, PayRounding.HalfAwayFromZero).Problem);
        Assert.Equal(BonusRules.BasisNotFixed, BonusRules.Line(id, Policy(BonusPolicy.PercentOfComponent, percent: 10m), joined, day, null, true, 2, PayRounding.HalfAwayFromZero).Problem);
    }

    [Fact]
    public void FR_HRM_PAY_08_a_bonus_policy_without_the_value_its_basis_needs_is_refused_no_default()
    {
        static JsonElement P(string json) => JsonDocument.Parse(json).RootElement;
        Assert.NotNull(BonusPolicy.Read(P("""{"bonusKind":"eid","componentCode":"TEST_BONUS","basis":"fixed_amount","amount":1000,"runKind":"regular"}""")));
        Assert.Null(BonusPolicy.Read(P("""{"bonusKind":"eid","componentCode":"TEST_BONUS","basis":"fixed_amount","runKind":"regular"}""")));
        Assert.Null(BonusPolicy.Read(P("""{"bonusKind":"eid","componentCode":"TEST_BONUS","basis":"percent_of_component","percent":10,"runKind":"off_cycle"}""")));
        Assert.Equal(BonusPolicy.OffCycle, BonusPolicy.Read(P("""{"bonusKind":"eid","componentCode":"TEST_BONUS","basis":"multiple_of_component","multiple":2,"basisComponentCode":"BASIC","runKind":"off_cycle"}"""))!.RunKind);
    }

    [Fact]
    public void FR_HRM_PAY_15_run_kinds_lock_attendance_and_pay_the_period_only_for_regular_and_final_settlement_runs()
    {
        Assert.Equal(["regular", "bonus", "correction", "final_settlement", "advance", "expense_payment", "held_release", "early_salary"], PayRunKinds.All); // S1.62b added two, S1.82a the last
        Assert.True(PayRunKinds.LocksAttendance(PayRunKinds.Regular) && PayRunKinds.LocksAttendance(PayRunKinds.FinalSettlement));
        Assert.False(PayRunKinds.LocksAttendance(PayRunKinds.Bonus) || PayRunKinds.LocksAttendance(PayRunKinds.Advance) || PayRunKinds.LocksAttendance(PayRunKinds.Correction));
        Assert.True(PayRunKinds.PaysPeriod(PayRunKinds.FinalSettlement));
        Assert.False(PayRunKinds.PaysPeriod(PayRunKinds.Correction));
    }

    [Fact]
    public void FR_HRM_PAY_09_FR_XM_27_every_off_cycle_key_has_an_English_and_a_different_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        var keys = File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/OffCycle/SalaryHoldService.cs"))
            .Concat(File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/OffCycle/ResultReversalService.cs")))
            .Concat(File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/OffCycle/BonusBatchService.cs")))
            .Concat(File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/OffCycle/OffCycleRunCreator.cs")))
            .Concat(File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/Retro/RetroAdjustmentService.cs")))
            .Where(l => l.Contains("public const string", StringComparison.Ordinal) && l.Contains("P + \"", StringComparison.Ordinal))
            .Select(l => l[(l.IndexOf("P + \"", StringComparison.Ordinal) + 5)..l.LastIndexOf('"')]).ToList();
        Assert.NotEmpty(keys);
        string[] fixedKeys = [TaxCalculation.OffCycleTreatment, ContributionCalculation.OffCycleBase, "errors.hrm.pay.run.advance_changed", "errors.hrm.pay.run.reversal_uncorrected",
            "errors.hrm.pay.run.not_cancellable", "errors.hrm.pay.run.holds_in_run", .. BonusRules.LineProblems, BonusRules.PolicyInvalid];
        var all = keys.Select(k => k.Contains('.', StringComparison.Ordinal) ? k : k).ToList();
        Assert.All(fixedKeys, k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
        Assert.All(OffCyclePermissions.HandWritten, p => Assert.True(en.ContainsKey("permissions." + p) && ur.ContainsKey("permissions." + p), p));
        Assert.True(all.Count >= 30, "the services declare their keys with the P prefix");
    }

    /// <summary>A test-only calculator: 10% of the earnings it is shown, noting whether it was told the employee is off-cycle. Not a statutory rule of any country.</summary>
    private sealed class TestTax : IStatutoryCalculator
    {
        public bool SawOffCycle { get; private set; }

        public string Code => "test_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("statutory");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context)
        {
            SawOffCycle |= context.OffCycle;
            return new StatutoryOutcome(PayRounding.Internal(context.Lines.Where(l => l.Kind == "earning").Sum(l => l.Amount) * 0.1m), null, []);
        }
    }
}
