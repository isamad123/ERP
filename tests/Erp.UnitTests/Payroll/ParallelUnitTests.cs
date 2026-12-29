using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The parallel-run comparison rules (slice S1.62a, FR-HRM-PAY-35, FR-XM-32): tolerance, rounding detection, every class, cause hints and the report head on hand-worked examples.
/// Amounts are fictional TEST figures; no statutory value anywhere.
/// </summary>
public sealed partial class ParallelUnitTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [GeneratedRegex("\"(errors\\.hrm\\.parallel\\.[a-z_]+)\"")]
    private static partial Regex ParallelKey();

    private static readonly ParallelTolerance Tol = new(Amount: 5m, Percent: 0.01m, RoundingUnit: 1m);
    private static readonly Guid Basic = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Allowance = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid Loan = Guid.Parse("00000000-0000-0000-0000-0000000000a3");
    private static readonly Guid E1 = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid E2 = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Dictionary<Guid, string> Codes = new() { [Basic] = "BASIC", [Allowance] = "ALLOW", [Loan] = "LOAN" };

    [Theory]
    [InlineData(1000, 1000, ParallelClasses.Match)]            // equal
    [InlineData(1000, 1000.4, ParallelClasses.Rounding)]       // 0.4 is at most the rounding unit 1
    [InlineData(1000, 1001, ParallelClasses.Rounding)]         // exactly the unit
    [InlineData(1000, 1004, ParallelClasses.WithinTolerance)]  // 4 is above the unit, at most the absolute 5
    [InlineData(1000, 1010, ParallelClasses.WithinTolerance)]  // 10 is above 5 but at most 1% of 1000 = 10
    [InlineData(1000, 1010.01, ParallelClasses.AmountDifference)]
    [InlineData(1000, 990, ParallelClasses.WithinTolerance)]   // a negative difference counts by its size
    [InlineData(0, 0, ParallelClasses.Match)]                  // a present zero on both sides matches
    [InlineData(0, 2, ParallelClasses.WithinTolerance)]        // percent of zero is zero, but 2 is at most the absolute 5
    [InlineData(0, 6, ParallelClasses.AmountDifference)]
    public void FR_HRM_PAY_35_amounts_are_classified_by_rounding_unit_then_absolute_then_percent_tolerance(double legacy, double ours, string expected)
    {
        Assert.Equal(expected, ParallelRules.Classify((decimal)legacy, (decimal)ours, Tol));
    }

    [Fact]
    public void FR_HRM_PAY_35_without_a_rounding_unit_nothing_is_called_rounding()
    {
        var none = new ParallelTolerance(0m, 0m, null);
        Assert.Equal(ParallelClasses.AmountDifference, ParallelRules.Classify(100m, 100.01m, none));
        Assert.Equal(ParallelClasses.Match, ParallelRules.Classify(100m, 100m, none));
    }

    [Fact]
    public void FR_HRM_PAY_35_a_side_that_is_missing_is_only_legacy_or_only_ours_and_a_present_zero_is_not_missing()
    {
        Assert.Equal(ParallelClasses.OnlyLegacy, ParallelRules.Classify(10m, null, Tol));
        Assert.Equal(ParallelClasses.OnlyOurs, ParallelRules.Classify(null, 10m, Tol));
        Assert.Equal(ParallelClasses.Match, ParallelRules.Classify(0m, 0m, Tol));
        Assert.Throws<ArgumentException>(() => ParallelRules.Classify(null, null, Tol));
    }

    [Theory]
    [InlineData(5d, 0.01, null)]
    [InlineData(0d, 0d, null)]
    [InlineData(null, 0.01, "errors.hrm.parallel.tolerance_required")]
    [InlineData(5d, null, "errors.hrm.parallel.tolerance_required")]
    [InlineData(-1d, 0.01, "errors.hrm.parallel.tolerance_invalid")]
    [InlineData(5d, 1.5, "errors.hrm.parallel.tolerance_invalid")]
    public void FR_HRM_PAY_35_the_tolerance_has_no_default_and_needs_both_numbers(double? amount, double? percent, string? expected) =>
        Assert.Equal(expected, ParallelRules.CheckTolerance(amount is null ? null : (decimal)amount, percent is null ? null : (decimal)percent));

    [Fact]
    public void FR_HRM_PAY_35_an_unmapped_component_and_an_unmatched_employee_are_reported_never_counted_as_zero()
    {
        var legacy = new List<ParallelLegacyLine>
        {
            new(1, "E-1", E1, "B", Basic, false, true, 1000m),
            new(2, "E-1", E1, "XTRA", null, false, false, 50m),          // matched employee, code without a mapping
            new(3, "GHOST", null, "B", Basic, false, true, 700m),        // nobody has this key
        };
        var ours = new List<ParallelOurResult> { new(E1, "E-1", new Dictionary<Guid, decimal> { [Basic] = 1000m }, null) };
        var rows = ParallelRules.Compare(legacy, ours, Codes, new Dictionary<Guid, ParallelFacts>(), Tol);
        Assert.Collection(rows,
            r => { Assert.Equal(ParallelClasses.UnmatchedEmployee, r.Class); Assert.Equal("GHOST", r.EmployeeKey); Assert.Equal(700m, r.LegacyAmount); Assert.Null(r.OurAmount); Assert.Null(r.Difference); },
            r => { Assert.Equal(ParallelClasses.Unmapped, r.Class); Assert.Equal("XTRA", r.ComponentCode); Assert.Equal(50m, r.LegacyAmount); Assert.Null(r.OurAmount); Assert.Contains(r.Hints, h => h.Code == "no_mapping"); },
            r => { Assert.Equal(ParallelClasses.Match, r.Class); Assert.Equal(0m, r.Difference); });
    }

    [Fact]
    public void FR_HRM_PAY_35_several_legacy_rows_of_one_component_add_up_and_net_is_compared_on_its_own()
    {
        var legacy = new List<ParallelLegacyLine>
        {
            new(1, "E-1", E1, "B1", Basic, false, true, 600m),
            new(2, "E-1", E1, "B2", Basic, false, true, 400.5m),   // BASIC legacy = 1000.5
            new(3, "E-1", E1, "NET", null, true, true, 900m),
        };
        var ours = new List<ParallelOurResult> { new(E1, "E-1", new Dictionary<Guid, decimal> { [Basic] = 1000m }, 930m) };
        var rows = ParallelRules.Compare(legacy, ours, Codes, new Dictionary<Guid, ParallelFacts>(), Tol);
        var basic = rows.Single(r => r.ComponentId == Basic);
        Assert.Equal(1000.5m, basic.LegacyAmount);
        Assert.Equal(-0.5m, basic.Difference);
        Assert.Equal(ParallelClasses.Rounding, basic.Class);
        var net = rows.Single(r => r.IsNet);
        Assert.Equal(30m, net.Difference);                     // 930 - 900
        Assert.Equal(ParallelClasses.AmountDifference, net.Class); // 30 > 5 and > 1% of 900 = 9
    }

    [Fact]
    public void FR_HRM_PAY_35_a_component_on_one_side_only_and_an_employee_missing_on_one_side_get_their_classes_and_hints()
    {
        var legacy = new List<ParallelLegacyLine>
        {
            new(1, "E-1", E1, "B", Basic, false, true, 1000m),
            new(2, "E-2", E2, "B", Basic, false, true, 800m),            // E-2 is not in our run
        };
        var ours = new List<ParallelOurResult>
        {
            new(E1, "E-1", new Dictionary<Guid, decimal> { [Basic] = 1000m, [Allowance] = 200m }, null),
        };
        var facts = new Dictionary<Guid, ParallelFacts> { [E1] = ParallelFacts.None with { UnpaidLeaveDays = 2.5m } };
        var rows = ParallelRules.Compare(legacy, ours, Codes, facts, Tol);
        var allowance = rows.Single(r => r.ComponentId == Allowance);
        Assert.Equal(ParallelClasses.OnlyOurs, allowance.Class);
        Assert.Contains(allowance.Hints, h => h.Code == "component_one_side" && h.Evidence["side"] == "ours");
        Assert.Contains(allowance.Hints, h => h.Code == "unpaid_leave" && h.Evidence["days"] == "2.5");
        var absent = rows.Single(r => r.EmploymentId == E2);
        Assert.Equal(ParallelClasses.OnlyLegacy, absent.Class);
        Assert.Contains(absent.Hints, h => h.Code == "employee_not_in_run");
    }

    [Fact]
    public void FR_HRM_PAY_35_hints_come_from_facts_and_a_match_gets_none()
    {
        var facts = ParallelFacts.None with
        {
            JoinedInPeriod = true,
            LeftInPeriod = true,
            AttendanceExceptions = 3,
            ArrearsComponents = new HashSet<Guid> { Basic },
            LoanComponents = new HashSet<Guid> { Loan },
        };
        var codes = ParallelRules.Hints(ParallelClasses.AmountDifference, facts, Basic).Select(h => h.Code).ToList();
        Assert.Equal(["joined_in_period", "left_in_period", "attendance_exceptions", "arrears_line"], codes);
        Assert.Contains(ParallelRules.Hints(ParallelClasses.AmountDifference, facts, Loan), h => h.Code == "loan_installment");
        Assert.Empty(ParallelRules.Hints(ParallelClasses.Match, facts, Basic));
        Assert.Empty(ParallelRules.Hints(ParallelClasses.Rounding, facts, Basic));
        Assert.Empty(ParallelRules.Hints(ParallelClasses.WithinTolerance, facts, Basic));
    }

    [Fact]
    public void FR_HRM_PAY_35_the_head_counts_employees_by_result_and_accepted_differences_are_not_unexplained()
    {
        // Four people: E-A exact; E-B only rounding; E-C an amount difference that was accepted; E-D an unaccepted difference; plus a ghost key.
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var rows = new List<(Guid? EmploymentId, string? Key, string Class, bool Accepted, bool IsNet, decimal? Difference)>
        {
            (a, "A", ParallelClasses.Match, false, false, 0m),
            (a, "A", ParallelClasses.Match, false, true, 0m),
            (b, "B", ParallelClasses.Rounding, false, false, 0.5m),
            (c, "C", ParallelClasses.AmountDifference, true, false, 20m),
            (c, "C", ParallelClasses.AmountDifference, true, true, 9_900.60m),
            (d, "D", ParallelClasses.AmountDifference, false, false, 30m),
            (d, "D", ParallelClasses.AmountDifference, false, true, 30m),
            (null, "GHOST", ParallelClasses.UnmatchedEmployee, false, false, null),
        };
        var s = ParallelRules.Summarize(rows);
        Assert.Equal(5, s.Employees);
        Assert.Equal(1, s.Matching);
        Assert.Equal(1, s.WithinTolerance);   // B (rounding)
        Assert.Equal(1, s.Accepted);          // C: a figure of its own, never "within tolerance" (G23, R-3637)
        Assert.Equal(2, s.AcceptedRows);
        Assert.Equal(9_900.60m, s.AcceptedNetDifference);
        Assert.Equal(2, s.Differing);         // D and the ghost
        Assert.Equal(0.4m, s.MatchingFraction); // (1 + 1) / 5
        Assert.Equal(9_930.60m, s.TotalNetDifference); // only the net rows with both sides: 0 + 9,900.60 + 30
        Assert.Equal(3, s.Unexplained);       // D twice and the ghost
        Assert.Equal(4, s.ByClass[ParallelClasses.AmountDifference]);
        Assert.False(ParallelRules.MaySignOff(s));
    }

    [Fact]
    public void G23_B95_FR_HRM_PAY_35_one_accepted_difference_of_9900_60_is_not_a_hundred_percent_and_one_unaccepted_row_of_the_same_person_still_counts_as_differing()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var s = ParallelRules.Summarize([(a, "A", ParallelClasses.Match, false, true, 0m), (b, "B", ParallelClasses.AmountDifference, true, true, 9_900.60m)]);
        Assert.Equal((1, 0, 1, 0), (s.Matching, s.WithinTolerance, s.Accepted, s.Differing));
        Assert.Equal(0.5m, s.MatchingFraction);
        Assert.True(ParallelRules.MaySignOff(s)); // everything is explained: the sign-off may be asked for, on an honest figure

        var open = ParallelRules.Summarize([(b, "B", ParallelClasses.AmountDifference, true, true, 9_900.60m), (b, "B", ParallelClasses.OnlyLegacy, false, false, null)]);
        Assert.Equal((0, 1), (open.Accepted, open.Differing));
        Assert.False(ParallelRules.MaySignOff(open));

        // An acceptance without a net row (a component, or somebody the other system does not have) has no net amount: unknown, never zero.
        Assert.Null(ParallelRules.Summarize([(null, "GHOST", ParallelClasses.UnmatchedEmployee, true, false, null)]).AcceptedNetDifference);
    }

    [Fact]
    public void FR_HRM_PAY_35_without_net_rows_the_total_net_difference_is_unknown_not_zero_and_an_empty_head_has_no_percentage()
    {
        var s = ParallelRules.Summarize([(Guid.NewGuid(), "A", ParallelClasses.Match, false, false, 0m)]);
        Assert.Null(s.TotalNetDifference);
        Assert.Equal(1m, s.MatchingFraction);
        var empty = ParallelRules.Summarize([]);
        Assert.Null(empty.MatchingFraction);
        Assert.Equal(0, empty.Employees);
    }

    [Fact]
    public void FR_XM_32_nobody_signs_off_a_comparison_they_imported_compared_or_accepted_a_difference_of()
    {
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.Equal("errors.hrm.parallel.own_comparison", ParallelRules.CheckSigner(me, [other, me]));
        Assert.Null(ParallelRules.CheckSigner(me, [other, null]));
    }

    [Theory]
    [InlineData(null, 5, ParallelReadiness.NotConfigured)]
    [InlineData(0, 5, ParallelReadiness.NotConfigured)]
    [InlineData(2, 1, ParallelReadiness.Failed)]
    [InlineData(2, 2, ParallelReadiness.Passed)]
    [InlineData(2, 3, ParallelReadiness.Passed)]
    public void FR_HRM_PAY_35_the_readiness_item_is_not_configured_until_the_cycles_setting_is_set_and_passes_only_with_that_many_signed_off(int? required, int signedOff, ParallelReadiness expected) =>
        Assert.Equal(expected, ParallelRules.Readiness(required, signedOff));

    [Fact]
    public void FR_HRM_ROL_01_the_parallel_permissions_are_in_the_manifest_and_every_text_and_error_key_exists_in_english_and_urdu()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var declared = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.All(ParallelPermissions.HandWritten, c => Assert.Contains(c, declared));
        var folder = Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "parallel.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "parallel.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(ParallelPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));

        // Every error key the tool answers with has a text.
        var sources = Directory.GetFiles(Path.Combine(Root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => f.Contains("Parallel", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal));
        var used = sources.SelectMany(f => ParallelKey().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
    }
}
