using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The what-if simulation of slice S1.75a item 1 as pure rules (FR-HRM-PAY-36): a change set is a list of pure transformations of a stored snapshot, calculated by the same engine as
/// the run, and the difference is read per person and per component. Every expected value is worked out by hand in the test's comment. TEST ONLY amounts and a test-only
/// calculator (10% of the earnings it is shown); no statutory value (AS-4).
/// </summary>
public sealed class WhatIfUnitTests
{
    private static readonly DateOnly Start = new(2027, 4, 1); // April 2027: 30 days
    private static readonly DateOnly End = new(2027, 4, 30);
    private static readonly Guid Structure = Guid.CreateVersion7();
    private static readonly IStatutoryCalculator[] Calculators = [new TestTax()];

    private sealed record Stage(PaySnapshot Snapshot, Guid Basic, Guid House, Guid Absence, Guid Note, Guid Tax);

    /// <summary>
    /// TEST ONLY: BASIC fixed 100,000 by calendar days, HOUSE 45% of BASIC, ABSENCE a deduction of 1,000 per absent day, an informational NOTE of 1, TEST_TAX 10% of the earnings.
    /// By hand with no absence: gross 145,000, TEST_TAX 14,500, net 130,500.
    /// </summary>
    private static Stage Build(int absentDays = 0, decimal basic = 100_000m)
    {
        Guid basicId = Guid.CreateVersion7(), houseId = Guid.CreateVersion7(), absenceId = Guid.CreateVersion7(), noteId = Guid.CreateVersion7(), taxId = Guid.CreateVersion7();
        var employment = Guid.CreateVersion7();
        SnapshotVersion V(string method, string rule = "none", Guid[]? bases = null, string? formula = null, bool statutory = false) =>
            new(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, formula, bases ?? [], null, rule, null, null,
                statutory ? new Dictionary<string, bool> { ["statutory"] = true } : new Dictionary<string, bool> { ["taxable"] = true }, null);
        var components = new List<SnapshotComponent>
        {
            new(basicId, "BASIC", "earning", 1, [V("fixed", "calendar_days")]),
            new(houseId, "HOUSE", "earning", 2, [V("percent_of", bases: [basicId])]),
            new(absenceId, "ABSENCE", "deduction", 3, [V("formula", formula: "$absent_days * 1000")]),
            new(noteId, "NOTE", "informational", 5, [V("fixed")]),
            new(taxId, "TEST_TAX", "deduction", 9, [V("fixed", statutory: true)]),
        };
        var rows = components.Select(c => new SnapshotStructureRow(Guid.CreateVersion7(), Structure, c.ComponentId, c.PayslipOrder, null, c.Code == "HOUSE" ? 45m : null, false, "PKR", new DateOnly(2026, 1, 1), null)).ToList();
        var inputs = Enumerable.Range(1, absentDays).Select(i => new PayInputItem(employment, "attendance", "hrm.attendance_days", null, PayInputNames.AbsentDays, 1m, Start.AddDays(i))).ToList();
        var snapshot = new PaySnapshot(
            "S1.35b.3", // frozen by an earlier engine: the simulation reads it with today's engine on both sides
            new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 10, Start, End, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(employment, "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(Start, End)]),
            [],
            new SnapshotDays(true, []),
            [new SnapshotCompensation(Guid.CreateVersion7(), Structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(basicId, basic, null, null), new SnapshotCompensationLine(noteId, 1m, null, null)])],
            rows,
            components,
            [],
            inputs,
            [],
            new Dictionary<string, JsonElement>());
        return new Stage(snapshot, basicId, houseId, absenceId, noteId, taxId);
    }

    private static PayCalculation Calc(PaySnapshot s)
    {
        var calc = PayEngine.Calculate(s, Calculators);
        Assert.True(calc.Complete, string.Join(", ", calc.Problems.Select(p => p.Key + ":" + p.Subject)));
        return calc;
    }

    /// <summary>The stored snapshot as the simulation reads it: the same facts, today's engine version.</summary>
    private static PaySnapshot Now(Stage s) => RetroRules.Current(s.Snapshot);

    private static WhatIfPerson Compare(Stage s, PaySnapshot? changed) =>
        WhatIfRules.Compare(s.Snapshot.Employment.EmploymentId, Calc(RetroRules.Current(s.Snapshot)), changed is null ? Calc(RetroRules.Current(s.Snapshot)) : Calc(changed), hypothetical: false, removed: false);

    // ------------------------------------------------------------------ a percentage raise

    [Fact]
    public void FR_HRM_PAY_36_a_raise_from_the_first_day_changes_each_component_and_the_tax_the_calculator_takes_on_it()
    {
        var s = Build();
        var raised = WhatIfRules.Raise(Now(s), Start, 10m, null);
        Assert.NotNull(raised);
        var p = Compare(s, raised);
        // By hand: BASIC 100,000 x 1.10 = 110,000 (+10,000); HOUSE 45% of it = 49,500 (+4,500); gross 159,500 (+14,500); TEST_TAX 10% = 15,950 (+1,450); net 143,550 (+13,050).
        Assert.True(p.Changed && p.Comparable);
        Assert.Equal([("BASIC", 10_000m), ("HOUSE", 4_500m), ("TEST_TAX", 1_450m)], p.Lines.Where(l => l.Difference != 0m).Select(l => (l.Code, l.Difference)).ToList());
        Assert.Equal((145_000m, 130_500m), (p.Before.Gross, p.Before.Net));
        Assert.Equal((159_500m, 143_550m), (p.After.Gross, p.After.Net));
        Assert.Equal(13_050m, p.NetDifference);
        Assert.True(p.Lines.Single(l => l.Code == "TEST_TAX").Statutory);
        Assert.DoesNotContain(p.Lines, l => l.Code == "NOTE"); // an informational line carries no money
    }

    [Fact]
    public void FR_HRM_PAY_36_a_raise_equals_the_run_worked_out_from_a_snapshot_with_the_new_amounts_the_oracle_of_the_pure_engine()
    {
        var s = Build();
        // The oracle: a person typing the revised amount for real (110,000 from the 1st) gives the snapshot a real recalculation reads.
        var real = Build(basic: 110_000m);
        var simulated = Calc(WhatIfRules.Raise(Now(s), Start, 10m, null)!);
        var recalculated = Calc(RetroRules.Current(real.Snapshot));
        Assert.Equal(recalculated.Net, simulated.Net);
        Assert.Equal(recalculated.Gross, simulated.Gross);
        Assert.Equal(recalculated.Deductions, simulated.Deductions);
        Assert.Equal(recalculated.Lines.Select(l => (l.Code, l.Amount)).OrderBy(x => x.Code, StringComparer.Ordinal).ToList(), simulated.Lines.Select(l => (l.Code, l.Amount)).OrderBy(x => x.Code, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void FR_HRM_PAY_36_a_raise_from_the_middle_of_the_period_splits_the_row_and_pays_each_half_by_the_engines_own_rule()
    {
        var s = Build();
        var mid = new DateOnly(2027, 4, 16);
        var raised = WhatIfRules.Raise(Now(s), mid, 10m, null)!;
        // Two rows: the old to the 16th (exclusive), the raised from it, one assignment. By hand: BASIC by calendar days 100,000 x 15/30 + 110,000 x 15/30 = 105,000 (+5,000);
        // HOUSE has no pro-rata rule: the last segment's value, 45% of 110,000 = 49,500 (+4,500), as the retroactive what-if of S1.39a.
        Assert.Equal([(new DateOnly(2026, 1, 1), (DateOnly?)mid, 100_000m), (mid, null, 110_000m)], raised.Compensation.OrderBy(c => c.ValidFrom).Select(c => (c.ValidFrom, c.ValidTo, c.Lines[0].Amount!.Value)).ToList());
        Assert.Equal([("BASIC", 5_000m), ("HOUSE", 4_500m)], Compare(s, raised).Lines.Where(l => l.Difference != 0m && !l.Statutory).Select(l => (l.Code, l.Difference)).ToList());
    }

    [Fact]
    public void FR_HRM_PAY_36_a_raise_names_its_components_and_leaves_percent_lines_and_the_rest_alone()
    {
        var s = Build();
        // HOUSE has no amount line of its own (a percent of BASIC): raising only HOUSE changes nothing and the person is listed as not changed.
        Assert.Null(WhatIfRules.Raise(Now(s), Start, 10m, new HashSet<Guid> { s.House }));
        // Only BASIC: BASIC +10,000 and the percent line follows it.
        var only = WhatIfRules.Raise(Now(s), Start, 10m, new HashSet<Guid> { s.Basic })!;
        Assert.Equal(110_000m, only.Compensation.Single(c => c.ValidTo is null).Lines.Single(l => l.ComponentId == s.Basic).Amount);
        Assert.Equal(1m, only.Compensation.Single(c => c.ValidTo is null).Lines.Single(l => l.ComponentId == s.Note).Amount); // not named: unchanged
        // A fall of 10%: BASIC 90,000, HOUSE 40,500, gross 130,500, tax 13,050, net 117,450 (-13,050).
        Assert.Equal(-13_050m, Compare(s, WhatIfRules.Raise(Now(s), Start, -10m, null)).NetDifference);
        // A raise after the period changes nothing in it; 0% changes no amount.
        Assert.Null(WhatIfRules.Raise(Now(s), Start, 0m, null));
        Assert.Null(WhatIfRules.Raise(Now(Build()) with { Compensation = [] }, Start, 10m, null));
    }

    [Fact]
    public void FR_HRM_PAY_36_a_proposed_compensation_is_the_same_rows_the_retroactive_preview_builds()
    {
        var s = Build();
        var mid = new DateOnly(2027, 4, 16);
        var rows = WhatIfRules.ProposedCompensation(s.Snapshot.Compensation, mid, Structure, "PKR", [new RetroProposalLine(s.Basic, 110_000m, null, null), new RetroProposalLine(s.Note, 1m, null, null)]);
        var (changed, problems) = RetroRules.WhatIf(s.Snapshot, new RetroFacts(rows, [], [], null, null, []));
        Assert.Empty(problems);
        // The same half-and-half pay as the raise from the 16th: BASIC +5,000, HOUSE +4,500.
        Assert.Equal([("BASIC", 5_000m), ("HOUSE", 4_500m)], Compare(s, changed).Lines.Where(l => l.Difference != 0m && !l.Statutory).Select(l => (l.Code, l.Difference)).ToList());
        Assert.Equal(2, rows.Count);
        Assert.Equal(mid, rows[0].ValidTo);
    }

    // ------------------------------------------------------------------ a component version

    [Fact]
    public void FR_HRM_PAY_36_a_component_version_replaces_the_frozen_versions_from_its_first_day_and_never_a_component_the_run_did_not_pay()
    {
        var s = Build(absentDays: 2);
        var oldVersion = s.Snapshot.Components.Single(c => c.ComponentId == s.Absence).Versions.Single();
        Assert.Equal(2_000m, Calc(RetroRules.Current(s.Snapshot)).Lines.Single(l => l.Code == "ABSENCE").Amount); // 2 days x 1,000
        var doubled = oldVersion with { VersionId = Guid.CreateVersion7(), ValidFrom = new DateOnly(2027, 1, 1), Formula = "$absent_days * 2000" };
        var changed = WhatIfRules.ComponentVersion(Now(s), s.Absence, doubled)!;
        // By hand: 2 x 2,000 = 4,000 (+2,000 deducted); the old version ends where the new starts; earnings and the tax on them do not move: net -2,000.
        var p = Compare(s, changed);
        Assert.Equal([("ABSENCE", 2_000m)], p.Lines.Where(l => l.Difference != 0m).Select(l => (l.Code, l.Difference)).ToList());
        Assert.Equal(-2_000m, p.NetDifference);
        var versions = changed.Components.Single(c => c.ComponentId == s.Absence).Versions;
        Assert.Equal([(new DateOnly(2026, 1, 1), (DateOnly?)new DateOnly(2027, 1, 1)), (new DateOnly(2027, 1, 1), null)], versions.OrderBy(v => v.ValidFrom).Select(v => (v.ValidFrom, v.ValidTo)).ToList());
        Assert.Null(WhatIfRules.ComponentVersion(Now(s), Guid.CreateVersion7(), doubled)); // a component this person's pay does not hold
    }

    // ------------------------------------------------------------------ headcount

    [Fact]
    public void FR_HRM_PAY_36_a_hypothetical_person_has_a_stable_identity_of_their_own_and_a_removed_person_compares_against_nothing()
    {
        var s = Build();
        var template = s.Snapshot.Employment.EmploymentId;
        var a = WhatIfRules.HypotheticalId(template, 1);
        Assert.Equal(a, WhatIfRules.HypotheticalId(template, 1));
        Assert.NotEqual(a, WhatIfRules.HypotheticalId(template, 2));
        Assert.NotEqual(template, a);
        Assert.Equal(0xF, a.ToByteArray()[7] >> 4); // the version nibble of a Guid in its byte order: no generator of ours produces it
        var clone = WhatIfRules.Clone(Now(s), a);
        Assert.Equal(a, clone.Employment.EmploymentId);
        Assert.Equal(s.Snapshot.Components, clone.Components);

        var added = WhatIfRules.Compare(a, null, Calc(clone), hypothetical: true, removed: false);
        Assert.True(added.Comparable && added.Changed && added.Hypothetical);
        Assert.Equal((0m, 130_500m), (added.Before.Net, added.After.Net));
        var left = WhatIfRules.Compare(template, Calc(RetroRules.Current(s.Snapshot)), null, hypothetical: false, removed: true);
        Assert.True(left.Comparable && left.Changed && left.Removed);
        Assert.Equal((130_500m, 0m, -130_500m), (left.Before.Net, left.After.Net, left.NetDifference));
    }

    // ------------------------------------------------------------------ the totals and the list

    [Fact]
    public void FR_HRM_PAY_36_the_totals_cover_everybody_comparable_and_the_list_keeps_the_biggest_movers_with_incomplete_people_first()
    {
        var all = new WhatIfRules.Accumulator(2);
        var raise = new[] { 10m, 20m, 30m, 0m };
        var stages = raise.Select(_ => Build()).ToList();
        for (var i = 0; i < stages.Count; i++)
        {
            var raised = raise[i] == 0m ? null : WhatIfRules.Raise(Now(stages[i]), Start, raise[i], null);
            all.Add(Compare(stages[i], raised), "E" + i);
        }

        // One person whose before side could not be worked out: counted incomplete, no money in the totals, listed first.
        var broken = new PayCalculation(false, [new PayProblem("errors.hrm.pay.calc.no_compensation")], [], 0m, 0m, 0m, 0m, 0m, 0m, 0m,
            new Dictionary<string, decimal>(), new Dictionary<string, decimal>(), [], "S1");
        var bad = WhatIfRules.Compare(Guid.CreateVersion7(), broken, Calc(RetroRules.Current(Build().Snapshot)), false, false);
        Assert.False(bad.Comparable);
        all.Add(bad, "E9");

        var summary = all.Summary();
        // By hand: nets 130,500 x 4 = 522,000 before; after +13,050, +26,100, +39,150 and 0 = +78,300; the broken person is in none of them.
        Assert.Equal((5, 3, 1), (summary.Employees, summary.Changed, summary.Incomplete));
        Assert.Equal(522_000m, summary.Before.Net);
        Assert.Equal(78_300m, summary.NetDifference);
        // By hand: BASIC +10,000 +20,000 +30,000 = 60,000; the tax the test calculator takes on the raised earnings (10% of 14,500 x 1, 2, 3) = 8,700 more.
        Assert.Equal((60_000m, 8_700m), (summary.Components.Where(c => c.Code == "BASIC").Sum(c => c.Difference), summary.Components.Where(c => c.Code == "TEST_TAX").Sum(c => c.Difference)));
        var listed = all.People();
        Assert.Equal(2, listed.Count);
        Assert.False(listed[0].Comparable); // the incomplete person first
        Assert.Equal(39_150m, listed[1].NetDifference); // then the biggest mover
        Assert.Equal(4, all.Candidates);
    }

    // ------------------------------------------------------------------ the change set

    [Fact]
    public void FR_HRM_PAY_36_a_change_set_is_checked_by_kind_before_anything_is_read()
    {
        Assert.Equal(WhatIfRules.NoChanges, WhatIfRules.Validate(null)["changes"][0]);
        Assert.Equal(WhatIfRules.NoChanges, WhatIfRules.Validate([])["changes"][0]);
        Assert.Equal(WhatIfRules.TooManyChanges, WhatIfRules.Validate([.. Enumerable.Range(0, WhatIfRules.MostChanges + 1).Select(_ => new WhatIfChange(WhatIfKinds.Raise, Percent: 1m))])["changes"][0]);
        Assert.Empty(WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Raise, Percent: 5m)]));
        Assert.Equal(WhatIfRules.PercentRequired, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Raise)])["changes[0].percent"][0]);
        Assert.Equal(WhatIfRules.PercentOutOfRange, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Raise, Percent: -100.5m)])["changes[0].percent"][0]);
        Assert.Equal(WhatIfRules.PercentOutOfRange, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Raise, Percent: 1000.01m)])["changes[0].percent"][0]);
        Assert.Equal(WhatIfRules.LinesRequired, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Compensation)])["changes[0].lines"][0]);
        Assert.Equal(WhatIfRules.ComponentRequired, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Compensation, Lines: [new RetroProposalLine(null, 1m, null, null)])])["changes[0].lines"][0]);
        Assert.Equal(WhatIfRules.VersionRequired, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.ComponentVersion)])["changes[0].versionId"][0]);
        Assert.Equal(WhatIfRules.VersionRequired, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.PolicyVersion)])["changes[0].versionId"][0]);
        Assert.Equal(WhatIfRules.HeadcountEmpty, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Headcount)])["changes[0]"][0]);
        Assert.Equal(WhatIfRules.CountInvalid, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Headcount, Count: 3)])["changes[0].count"][0]); // no employee to take as the example
        Assert.Equal(WhatIfRules.CountInvalid, WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Headcount, TemplateEmploymentId: Guid.NewGuid(), Count: WhatIfRules.MostAdded + 1)])["changes[0].count"][0]);
        Assert.Empty(WhatIfRules.Validate([new WhatIfChange(WhatIfKinds.Headcount, Remove: [Guid.NewGuid()])]));
        Assert.Equal(WhatIfRules.KindUnknown, WhatIfRules.Validate([new WhatIfChange("bonus")])["changes[0].kind"][0]);
        Assert.Equal(WhatIfRules.KindUnknown, WhatIfRules.Validate([new WhatIfChange(null)])["changes[0].kind"][0]);
        Assert.Equal(["compensation", "component_version", "headcount", "policy_version", "raise"], WhatIfKinds.All.Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void FR_HRM_PAY_36_every_simulation_key_and_the_permission_have_an_English_and_an_Urdu_text_and_a_permission_that_is_declared()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        string[] notes = ["same_snapshot", "recovery_cap", "inputs_frozen", "nothing_written", "engine_version"];
        Assert.All([.. WhatIfRules.Keys, .. notes.Select(n => "hrm.pay.whatif.note." + n), "permissions.hrm.pay.simulate"], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
        var permissions = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.Contains("\"code\": \"hrm.pay.simulate\"", permissions, StringComparison.Ordinal);
        Assert.Equal(["hrm.pay.simulate"], WhatIfPermissions.HandWritten);
    }

    /// <summary>A test-only calculator: 10% of the earnings it is shown. Not a statutory rule of any country.</summary>
    private sealed class TestTax : IStatutoryCalculator
    {
        public string Code => "test_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("statutory");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context) =>
            new(PayRounding.Internal(context.Lines.Where(l => l.Kind == "earning").Sum(l => l.Amount) * 0.1m), null, []);
    }
}
