using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The final settlement of slice S1.43 as pure rules (FR-HRM-PAY-26, -27, FR-XM-29): the <c>final_settlement</c> policy and its check, notice pay and recovery, leave encashment at
/// separation, what stops completion and which resolution closes which open item.
/// <para><b>Every policy, formula and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, components <c>TEST_*</c>); none stands for any law, notice rule, leave
/// payout rule or end-of-service benefit (AS-4, R-002, R-185).</para>
/// </summary>
public sealed partial class SettlementUnitTests
{
    private static readonly string[] WageFlag = ["test_settlement_wage"];

    /// <summary>TEST ONLY: resignation recovers, termination pays, $wage / 30 per day, leave $wage / 26 per unit, rounded to 1 half up.</summary>
    private static SettlementRule Rule(SettlementNoticeRule? notice = null, SettlementLeaveRule? leave = null, bool withNotice = true, bool withLeave = true, decimal unit = 1m) => new(
        new Dictionary<string, string> { ["notice_pay"] = "TEST_NPAY", ["notice_recovery"] = "TEST_NREC", ["leave_encashment"] = "TEST_LENC" },
        new SettlementWageRule(WageFlag, []),
        withNotice ? notice ?? new SettlementNoticeRule(new Dictionary<string, string> { ["resignation"] = "recover", ["termination"] = "pay", ["retirement"] = "none" }, "$wage / 30 * $days") : null,
        withLeave ? leave ?? new SettlementLeaveRule("$wage / 26 * $units") : null,
        unit,
        "half_up");

    private static readonly SettlementWagePart[] Wage = [new("TEST_BASIC", "earning", WageFlag, 60000m), new("TEST_ALLOW", "earning", ["test_other"], 9000m)];

    private static NoticeFrozen Notice(string kind, DateOnly last, SettlementRule? rule = null, bool policy = true, string? waived = null, IReadOnlyList<SettlementWagePart>? wage = null) =>
        new(policy ? "TEST_SETTLE" : null, policy ? Guid.CreateVersion7() : null, policy ? rule ?? Rule() : null, null, kind, new DateOnly(2026, 3, 1), 30, last, waived, "PKR", wage ?? Wage);

    [Fact]
    public void FR_HRM_PAY_26_notice_money_follows_the_days_not_given_and_the_direction_the_policy_names_for_the_kind_of_leaving()
    {
        // Submitted 1 March with 30 days: full notice to 31 March. Leaving 21 March leaves 10 days not given.
        var recovered = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21)));
        Assert.Equal(SettlementLineOutcome.Calculated, recovered.Status);
        Assert.Equal(20000m, recovered.Amount); // TEST ONLY: 60,000 / 30 x 10
        Assert.Contains(recovered.Steps, s => s.Contains("10 days not given", StringComparison.Ordinal));
        Assert.True(recovered.AllowsCompletion);

        // The other direction of the same kind gives nothing; a termination pays the notice not given.
        Assert.Equal(SettlementLineOutcome.NotApplicable, SettlementCalculation.Notice("notice_pay", Notice("resignation", new DateOnly(2026, 3, 21))).Status);
        var paid = SettlementCalculation.Notice("notice_pay", Notice("termination", new DateOnly(2026, 3, 11)));
        Assert.Equal(40000m, paid.Amount);
        Assert.Equal(SettlementLineOutcome.NotApplicable, SettlementCalculation.Notice("notice_recovery", Notice("retirement", new DateOnly(2026, 3, 11))).Status);

        // The full notice given, or the shortfall waived: nothing, with the reason.
        var full = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 31)));
        Assert.Equal((SettlementLineOutcome.NotApplicable, 0m, SettlementCalculation.NoShortfall), (full.Status, full.Amount!.Value, full.ReasonKey));
        var waived = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21), waived: "TEST waiver"));
        Assert.Equal(SettlementCalculation.ShortfallWaived, waived.ReasonKey);
    }

    [Fact]
    public void FR_HRM_PAY_26_Q1_a_missing_notice_rule_is_rule_not_configured_never_zero()
    {
        var none = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21), policy: false));
        Assert.Equal((SettlementLineOutcome.RuleMissing, (decimal?)null, SettlementCalculation.NoRule), (none.Status, none.Amount, none.ReasonKey));
        Assert.False(none.AllowsCompletion);

        var noSection = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21), Rule(withNotice: false)));
        Assert.Equal((SettlementLineOutcome.RuleMissing, SettlementCalculation.NoticeRuleMissing), (noSection.Status, noSection.ReasonKey));

        var kindMissing = SettlementCalculation.Notice("notice_recovery", Notice("absconding", new DateOnly(2026, 3, 21)));
        Assert.Equal((SettlementLineOutcome.RuleMissing, SettlementCalculation.NoticeKindMissing), (kindMissing.Status, kindMissing.ReasonKey));

        // No shortfall needs no rule at all.
        Assert.Equal(SettlementLineOutcome.NotApplicable, SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 4, 2), policy: false)).Status);
    }

    [Fact]
    public void FR_HRM_PAY_26_the_wage_must_be_fixed_and_flagged_and_a_failing_formula_is_incomplete_with_rounding_last()
    {
        var open = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21), wage: [new("TEST_BASIC", "earning", WageFlag, null)]));
        Assert.Equal((SettlementLineOutcome.Incomplete, SettlementCalculation.WageNotFixed), (open.Status, open.ReasonKey));
        var unflagged = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21), wage: [new("TEST_BASIC", "earning", ["test_other"], 60000m)]));
        Assert.Equal((SettlementLineOutcome.Incomplete, SettlementCalculation.NoWage), (unflagged.Status, unflagged.ReasonKey));
        var broken = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21),
            Rule(notice: new SettlementNoticeRule(new Dictionary<string, string> { ["resignation"] = "recover" }, "$wage / 0 * $days"))));
        Assert.Equal((SettlementLineOutcome.Incomplete, SettlementCalculation.FormulaFailed), (broken.Status, broken.ReasonKey));

        // TEST ONLY: 60,000 / 7 x 10 = 85,714.2857..., rounded to 100 half up.
        var rounded = SettlementCalculation.Notice("notice_recovery", Notice("resignation", new DateOnly(2026, 3, 21),
            Rule(notice: new SettlementNoticeRule(new Dictionary<string, string> { ["resignation"] = "recover" }, "$wage / 7 * $days"), unit: 100m)));
        Assert.Equal(85700m, rounded.Amount);
        Assert.Contains(rounded.Steps, s => s.StartsWith("rounding to 100", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_26_leave_encashment_waits_for_the_separation_and_sums_each_type_by_the_policy_formula()
    {
        LeaveEncashmentFrozen F(IReadOnlyList<LeavePayout> payouts, string? waiting = null, bool policy = true, SettlementRule? rule = null) =>
            new(policy ? "TEST_SETTLE" : null, policy ? Guid.CreateVersion7() : null, policy ? rule ?? Rule() : null, null, payouts, waiting, "PKR", Wage);
        LeavePayout P(string code, decimal balance, decimal units) => new(Guid.CreateVersion7(), code, "days", 2026, balance, units, "TEST");

        var waits = SettlementCalculation.LeaveEncashment(F([], "TEST: not separated yet"));
        Assert.Equal((SettlementLineOutcome.Incomplete, SettlementCalculation.LeaveWaits), (waits.Status, waits.ReasonKey));
        Assert.False(waits.AllowsCompletion);

        Assert.Equal(SettlementLineOutcome.NotApplicable, SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 4m, 0m)])).Status); // the type lapses
        Assert.Equal(SettlementLineOutcome.NotApplicable, SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 4m, 0m)], policy: false)).Status); // no rule needed for nothing
        Assert.Equal(SettlementLineOutcome.RuleMissing, SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 4m, 4m)], policy: false)).Status);
        Assert.Equal((SettlementLineOutcome.RuleMissing, SettlementCalculation.LeaveRuleMissing),
            (SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 4m, 4m)], rule: Rule(withLeave: false))).Status, SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 4m, 4m)], rule: Rule(withLeave: false))).ReasonKey));

        // TEST ONLY: 60,000 / 26 = 2,307.69... per day: 13 days give 30,000 and 2.5 days 5,769.23 rounded to 5,769.
        var two = SettlementCalculation.LeaveEncashment(F([P("TEST_AL", 13m, 13m), P("TEST_CL", 2.5m, 2.5m)]));
        Assert.Equal(SettlementLineOutcome.Calculated, two.Status);
        Assert.Equal(30000m + 5769m, two.Amount);
    }

    [Fact]
    public void FR_XM_29_completion_is_refused_while_an_item_is_open_or_a_write_off_waits_or_a_line_has_no_rule_and_each_resolution_closes_its_kind()
    {
        SettlementLineState L(string? status, decimal amount = 1m, bool component = true) => new(Guid.CreateVersion7(), "gratuity", status, component ? Guid.CreateVersion7() : null, amount);
        SettlementItemState I(string source, string status, string? resolution = null) => new(source, Guid.CreateVersion7().ToString(), true, resolution, status);

        Assert.Equal([SettlementRules.NotCalculated], SettlementRules.Problems([], [], calculated: false));
        Assert.Empty(SettlementRules.Problems([L("calculated")], [I("loans", "resolved", "recovered"), I("approval", "closed")], true));
        foreach (var source in SettlementRules.Sources)
        {
            Assert.Contains(SettlementRules.ItemsOpen, SettlementRules.Problems([], [I(source, "open")], true));
        }

        Assert.Contains(SettlementRules.WriteOffWaiting, SettlementRules.Problems([], [I("assets", "pending", "written_off")], true));
        Assert.Contains(SettlementRules.LinesIncomplete, SettlementRules.Problems([L(SettlementLineOutcome.RuleMissing, 0m, false)], [], true));
        Assert.Contains(SettlementRules.LinesIncomplete, SettlementRules.Problems([L(SettlementLineOutcome.Incomplete, 0m, false)], [], true));
        Assert.Contains(SettlementRules.LineWithoutComponent, SettlementRules.Problems([L("calculated", 5m, false)], [], true));

        // Which resolution closes which kind (CR-099 S1.43 detail b): a write-off closes anything; recovery is for money; reassignment for tasks and approval tasks.
        // A medical claim is the exception (R-3540): HR refuses it or the company pays it.
        foreach (var source in SettlementRules.Sources)
        {
            Assert.Equal(source != "benefit_claims", SettlementRules.Allows(source, SettlementStatuses.WrittenOff));
        }

        Assert.True(SettlementRules.Allows("loans", SettlementStatuses.Recovered));
        Assert.True(SettlementRules.Allows("assets", SettlementStatuses.Recovered));
        Assert.True(SettlementRules.Allows("expenses", SettlementStatuses.Recovered));
        Assert.False(SettlementRules.Allows("clearance", SettlementStatuses.Recovered));
        Assert.False(SettlementRules.Allows("loans", SettlementStatuses.Reassigned));
        Assert.True(SettlementRules.Allows("clearance", SettlementStatuses.Reassigned));
        Assert.True(SettlementRules.Allows("approval", SettlementStatuses.Reassigned));
        Assert.False(SettlementRules.Allows("approval", SettlementStatuses.Reassigned, approvalRequest: true)); // a request the leaver raised cannot be handed over

        Assert.Equal("cleared", SettlementRules.Clearance([I("loans", "resolved", "recovered"), I("clearance", "resolved", "reassigned")]));
        Assert.Equal("waived", SettlementRules.Clearance([I("loans", "resolved", "written_off")]));
        Assert.True(SettlementRules.Recovers("notice_recovery"));
        Assert.False(SettlementRules.Recovers("gratuity"));
    }

    [Fact]
    public void AS_4_FR_HRM_POL_04_the_final_settlement_type_has_no_default_and_its_check_names_each_wrong_field()
    {
        using var manifest = JsonDocument.Parse(PolicyServices.TypeManifest);
        var type = manifest.RootElement.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("code").GetString() == FinalSettlementPolicy.PolicyType);
        Assert.DoesNotContain("\"default\"", type.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("one", type.GetProperty("cardinality").GetString());
        Assert.False(type.GetProperty("required").GetBoolean());

        // TEST ONLY parameters.
        var good = JsonDocument.Parse("""
            {"components":{"gratuity":"TEST_GRAT","notice_recovery":"TEST_NREC"},"wage":{"include":["test_settlement_wage"]},
             "notice":{"byKind":{"resignation":"recover"},"formula":"$wage / 30 * $days"},"leaveEncashment":{"formula":"$wage / 26 * $units"},"rounding":{"unit":1,"mode":"half_up"}}
            """).RootElement;
        Assert.Empty(FinalSettlementPolicy.Check(good));
        var rule = FinalSettlementPolicy.Read(good);
        Assert.Equal("TEST_NREC", rule.Components["notice_recovery"]);
        Assert.Equal("recover", rule.Notice!.ByKind["resignation"]);

        var bad = JsonDocument.Parse("""
            {"components":{"salary":"TEST_X"},"notice":{"byKind":{"holiday":"pay"},"formula":"$wage * $units"},"leaveEncashment":{"formula":"TEST_BASIC * $units"},"rounding":{"unit":0,"mode":"half_up"}}
            """).RootElement;
        var errors = FinalSettlementPolicy.Check(bad);
        Assert.Equal([FinalSettlementPolicy.KindUnknown], errors["components.salary"]);
        Assert.Equal([FinalSettlementPolicy.KindUnknown], errors["notice.byKind.holiday"]);
        Assert.Equal([FinalSettlementPolicy.FormulaNames], errors["notice.formula"]); // $units is the leave formula's input
        Assert.Equal([FinalSettlementPolicy.FormulaNames], errors["leaveEncashment.formula"]); // a component is never named
        Assert.Equal([FinalSettlementPolicy.Fields], errors["wage"]); // $wage needs the wage section
        Assert.Equal([FinalSettlementPolicy.RoundingUnitNotPositive], errors["rounding.unit"]);
    }

    [Fact]
    public void FR_HRM_PAY_26_every_settlement_key_and_permission_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "settlement.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "settlement.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(SettlementPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        Assert.All(SettlementCalculation.ProblemKeys.Concat(FinalSettlementPolicy.CheckKeys), k => Assert.True(en.ContainsKey(k), k));
        var sources = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains("Settlement", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var used = sources.SelectMany(f => Key().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Concat(sources.SelectMany(f => Suffix().Matches(File.ReadAllText(f)).Select(m => "errors.hrm.settlement." + m.Groups[1].Value))).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used.Where(k => !k.EndsWith('.')), k => Assert.True(en.ContainsKey(k) || en.ContainsKey(k.Replace("errors.hrm.settlement.", "errors.hrm.settlement.policy.", StringComparison.Ordinal)), k));
    }

    [GeneratedRegex("\"(errors\\.hrm\\.settlement\\.[a-z_.]+)\"")]
    private static partial Regex Key();

    [GeneratedRegex("\\bP \\+ \"([a-z_]+)\"")]
    private static partial Regex Suffix();
}
