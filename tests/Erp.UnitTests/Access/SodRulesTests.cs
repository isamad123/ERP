using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>
/// The pure rules of segregation of duties (slice S1.63c Build items 13 and 17; FR-KRN-IAM-15, FR-ADM-ROL-08): pairs, scopes, severity, effective dates,
/// periods and companies; and the shipped suggestion files.
/// </summary>
public sealed class SodRulesTests
{
    private static readonly DateOnly Today = new(2027, 3, 10);
    private static readonly Guid CompanyA = Guid.CreateVersion7();
    private static readonly Guid CompanyB = Guid.CreateVersion7();

    private static SodRule Rule(string code, string left, string right, string severity = SodRule.Block, string scope = SodRule.UserScope, DateOnly? from = null, DateOnly? to = null) =>
        new(Guid.CreateVersion7(), code, new Dictionary<string, string> { ["en"] = code, ["ur"] = code }, severity, scope, left, right, from ?? Today.AddDays(-30), to);

    private static SodHolding Hold(string permission, Guid? company = null, DateOnly? from = null, DateOnly? to = null, bool isNew = false, string role = "r") =>
        new(permission, Guid.CreateVersion7(), role, company, from ?? Today.AddDays(-10), to, isNew);

    [Fact]
    public void FR_KRN_IAM_15_one_person_holding_both_permissions_breaks_a_user_rule()
    {
        var rule = Rule("pay", "hrm.pay.run", "hrm.pay.run.approve");
        var conflicts = SodRuleSet.UserConflicts([rule], [Hold("hrm.pay.run", role: "officer"), Hold("hrm.pay.run.approve", isNew: true, role: "approver")], Today, onlyNew: true);
        var conflict = Assert.Single(conflicts);
        Assert.Equal("officer", conflict.Left!.RoleCode);
        Assert.Equal("approver", conflict.Right!.RoleCode);
        Assert.True(SodRuleSet.Refuses(conflicts));
    }

    [Fact]
    public void FR_KRN_IAM_15_a_rule_is_symmetric_and_one_role_holding_both_sides_breaks_it()
    {
        var rule = Rule("pay", "hrm.pay.run", "hrm.pay.run.approve");
        var role = Guid.CreateVersion7();
        var holdings = new[] { new SodHolding("hrm.pay.run.approve", role, "both", null, Today, null, true), new SodHolding("hrm.pay.run", role, "both", null, Today, null, true) };
        Assert.Single(SodRuleSet.UserConflicts([rule], holdings, Today, onlyNew: true));
    }

    [Fact]
    public void FR_KRN_IAM_15_a_change_is_checked_only_for_the_conflicts_it_brings()
    {
        var rule = Rule("pay", "hrm.pay.run", "hrm.pay.run.approve");
        var existing = new[] { Hold("hrm.pay.run"), Hold("hrm.pay.run.approve") };
        Assert.Empty(SodRuleSet.UserConflicts([rule], [.. existing, Hold("hrm.loans.create", isNew: true)], Today, onlyNew: true));
        Assert.Single(SodRuleSet.UserConflicts([rule], existing, Today, onlyNew: false)); // the report sees the old conflict
    }

    [Fact]
    public void FR_KRN_IAM_15_different_companies_do_not_conflict_but_all_companies_overlaps_every_company()
    {
        var rule = Rule("pay", "hrm.pay.run", "hrm.pay.run.approve");
        Assert.Empty(SodRuleSet.UserConflicts([rule], [Hold("hrm.pay.run", CompanyA), Hold("hrm.pay.run.approve", CompanyB, isNew: true)], Today, onlyNew: true));
        var conflict = Assert.Single(SodRuleSet.UserConflicts([rule], [Hold("hrm.pay.run", CompanyA), Hold("hrm.pay.run.approve", null, isNew: true)], Today, onlyNew: true));
        Assert.Equal(CompanyA, conflict.CompanyId);
    }

    [Fact]
    public void FR_KRN_IAM_16_periods_that_do_not_share_a_day_do_not_conflict()
    {
        var rule = Rule("pay", "hrm.pay.run", "hrm.pay.run.approve");
        // A temporary role ending on the 20th ('[)': its last day is the 19th) and one starting on the 20th never overlap.
        var temporary = Hold("hrm.pay.run", from: Today, to: Today.AddDays(10));
        Assert.Empty(SodRuleSet.UserConflicts([rule], [temporary, Hold("hrm.pay.run.approve", from: Today.AddDays(10), isNew: true)], Today, onlyNew: true));
        Assert.Single(SodRuleSet.UserConflicts([rule], [temporary, Hold("hrm.pay.run.approve", from: Today.AddDays(9), isNew: true)], Today, onlyNew: true));
        // An assignment already ended does not count.
        Assert.Empty(SodRuleSet.UserConflicts([rule], [Hold("hrm.pay.run", from: Today.AddDays(-20), to: Today), Hold("hrm.pay.run.approve", isNew: true)], Today, onlyNew: true));
        Assert.True(SodRuleSet.Overlap(Today, null, Today.AddYears(5), null));
        Assert.False(SodRuleSet.Overlap(Today, Today.AddDays(1), Today.AddDays(1), null));
    }

    [Fact]
    public void FR_KRN_IAM_15_only_rules_in_force_on_the_day_count()
    {
        var ended = Rule("old", "hrm.pay.run", "hrm.pay.run.approve", from: Today.AddDays(-30), to: Today);
        var future = Rule("later", "hrm.pay.run", "hrm.pay.run.approve", from: Today.AddDays(1));
        var holdings = new[] { Hold("hrm.pay.run"), Hold("hrm.pay.run.approve", isNew: true) };
        Assert.Empty(SodRuleSet.UserConflicts([ended, future], holdings, Today, onlyNew: true));
        Assert.Single(SodRuleSet.UserConflicts([future], holdings, Today.AddDays(1), onlyNew: true));
        Assert.False(ended.ActiveOn(Today));
        Assert.True(ended.ActiveOn(Today.AddDays(-1)));
    }

    [Fact]
    public void FR_KRN_IAM_15_warn_rules_never_refuse_and_document_rules_are_not_user_rules()
    {
        var warn = Rule("warn", "hrm.pay.run", "hrm.pay.run.approve", SodRule.Warn);
        var document = Rule("doc", "create:hrm.pay_runs", "approve:hrm.pay_run", scope: SodRule.DocumentScope);
        var conflicts = SodRuleSet.UserConflicts([warn, document], [Hold("hrm.pay.run"), Hold("hrm.pay.run.approve", isNew: true)], Today, onlyNew: true);
        Assert.Equal("warn", Assert.Single(conflicts).Rule.Code);
        Assert.False(SodRuleSet.Refuses(conflicts));
    }

    [Fact]
    public void FR_KRN_IAM_15_an_approval_finds_the_other_side_of_each_document_rule_naming_it()
    {
        var pay = Rule("pay_doc", "create:hrm.pay_runs", "approve:hrm.pay_run", scope: SodRule.DocumentScope);
        var hold = Rule("hold_doc", "create:hrm.salary_holds", "approve:hrm.salary_hold.release", scope: SodRule.DocumentScope);
        var user = Rule("user", "hrm.pay.run", "hrm.pay.run.approve");
        var partners = SodRuleSet.DocumentPartners([pay, hold, user], "approve:hrm.pay_run", Today);
        var (rule, other) = Assert.Single(partners);
        Assert.Equal("pay_doc", rule.Code);
        Assert.Equal("create:hrm.pay_runs", other);
        Assert.Equal("approve:hrm.pay_run", Assert.Single(SodRuleSet.DocumentPartners([pay], "create:hrm.pay_runs", Today)).Other);
        Assert.Empty(SodRuleSet.DocumentPartners([pay with { ValidTo = Today }], "approve:hrm.pay_run", Today));
    }

    [Theory]
    [InlineData("create:hrm.pay_runs", true)]
    [InlineData("approve:hrm.salary_hold.release", true)]
    [InlineData("change:iam.user_roles", true)]
    [InlineData("request:hrm.loan_application", true)]
    [InlineData("delete:hrm.pay_runs", false)]
    [InlineData("approve:pay_run", false)]
    [InlineData("approve:hrm.pay_run;drop", false)]
    [InlineData("hrm.pay.run", false)]
    public void FR_KRN_IAM_15_action_codes_have_a_known_verb_and_a_dotted_target(string code, bool valid)
    {
        Assert.Equal(valid, SodRuleSet.IsActionCode(code));
        Assert.Equal(valid, SodRuleSet.ParseAction(code) is not null);
    }

    [Fact]
    public void FR_KRN_IAM_15_a_definition_needs_a_severity_a_scope_and_two_different_sides_of_its_kind()
    {
        bool Known(string code) => code is "hrm.pay.run" or "hrm.pay.run.approve";
        Assert.Null(SodRuleSet.CheckDefinition("block", "user", "hrm.pay.run", "hrm.pay.run.approve", Known));
        Assert.Null(SodRuleSet.CheckDefinition("warn", "document", "create:hrm.pay_runs", "approve:hrm.pay_run", Known));
        Assert.Equal(SodCodes.ErrorSeverity, SodRuleSet.CheckDefinition("stop", "user", "hrm.pay.run", "hrm.pay.run.approve", Known));
        Assert.Equal(SodCodes.ErrorScope, SodRuleSet.CheckDefinition("block", "company", "hrm.pay.run", "hrm.pay.run.approve", Known));
        Assert.Equal(SodCodes.ErrorSameSides, SodRuleSet.CheckDefinition("block", "user", "hrm.pay.run", "hrm.pay.run", Known));
        Assert.Equal(SodCodes.ErrorUnknownPermission, SodRuleSet.CheckDefinition("block", "user", "hrm.pay.run", "hrm.nothing", Known));
        Assert.Equal(SodCodes.ErrorSide, SodRuleSet.CheckDefinition("block", "document", "hrm.pay.run", "approve:hrm.pay_run", Known));
        Assert.Equal(SodCodes.ErrorSide, SodRuleSet.CheckDefinition("block", "user", null, "hrm.pay.run", Known));
        Assert.True(SodRuleSet.IsRuleCode("hrm.pay_run_create_approve"));
        Assert.False(SodRuleSet.IsRuleCode("Hrm Pay"));
        Assert.False(SodRuleSet.IsRuleCode(new string('a', 41)));
    }

    [Fact]
    public void FR_KRN_IAM_15_the_shipped_suggestions_are_valid_inactive_data_in_both_languages()
    {
        var kernel = SodCatalog.Parse(SodCatalog.KernelManifest);
        var hrm = SodCatalog.Parse(SodCatalog.Embedded(typeof(Erp.Hrm.Infrastructure.Employments.EmploymentServices).Assembly, "Erp.Hrm.Infrastructure.Access.sod-rules.json"));
        var all = new SodCatalog([new SodSuggestionSource(SodCatalog.KernelManifest),
            new SodSuggestionSource(SodCatalog.Embedded(typeof(Erp.Hrm.Infrastructure.Employments.EmploymentServices).Assembly, "Erp.Hrm.Infrastructure.Access.sod-rules.json"))]);
        Assert.Equal(kernel.Count + hrm.Count, all.All.Count);
        Assert.All(all.All, s => Assert.True(s.Name.ContainsKey("ur") && s.Description.ContainsKey("ur"), s.Code));
        // The slice's six HR pairs (Build item 14): pay run, salary hold, loan, parallel run, bank account change, compensation.
        foreach (var code in new[] { "hrm.pay_run_create_approve", "hrm.salary_hold_create_release", "hrm.loan_create_approve", "hrm.parallel_import_signoff", "hrm.bank_account_change_approve", "hrm.travel_advance_approve_settle", "hrm.compensation_maintain_approve" })
        {
            Assert.NotNull(all.Find(code));
        }

        Assert.Throws<InvalidOperationException>(() => new SodCatalog([new SodSuggestionSource(SodCatalog.KernelManifest), new SodSuggestionSource(SodCatalog.KernelManifest)]));
        Assert.Throws<InvalidOperationException>(() => SodCatalog.Parse("""{"module":"x","rules":[{"code":"x.y","severity":"block","scope":"user","left":"a.b.c","right":"a.b.c","name":{"en":"x","ur":"x"},"description":{"en":"x","ur":"x"}}]}"""));
    }
}
