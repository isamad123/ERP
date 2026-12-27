using System.Text.Json;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.UnitTests.Privacy;

/// <summary>
/// Slice S1.53a (GHR-05, FR-HRM-PRV-04; rulings Q2 and Q3): the pure plan of an erasure, the texts, permissions, roles, routes, job and settings. Every period here is a FICTIONAL
/// TEST value; none stands for any law (AS-4, R-203).
/// </summary>
public sealed class PrivacyUnitTests
{
    private static readonly DateOnly Today = new(2030, 6, 15);
    private static readonly string[] None = [];

    private static readonly PersonalDataCategory Identity = new(PrivacyRules.Identity, PersonalDataActions.Anonymise, ["hrm.persons"], PrivacyRules.Identity);
    private static readonly PersonalDataCategory Contact = new("contact", PersonalDataActions.Erase, ["hrm.person_contacts"], "contact");
    private static readonly PersonalDataCategory Payroll = new("payroll", PersonalDataActions.Keep, ["hrm.pay_results"], "payroll", "privacy.keep.payroll", AttributesIdentity: true);
    private static readonly PersonalDataCategory Talent = new("talent", PersonalDataActions.Keep, ["hrm.goals"], "talent", "privacy.keep.talent");
    private static readonly PersonalDataCategory Account = new("account", PersonalDataActions.Anonymise, ["iam.users"], PrivacyRules.Identity);

    private static List<PrivacyRules.CategoryState> States(int records = 3, string? accountBlock = null) =>
    [
        new(Identity, records, null), new(Contact, records, null), new(Payroll, records, null), new(Talent, records, null), new(Account, records, accountBlock),
    ];

    private static Dictionary<string, PrivacyRules.Period> Periods(params (string Key, int Months, string Layer)[] set) =>
        set.ToDictionary(s => s.Key, s => new PrivacyRules.Period(s.Months, s.Layer), StringComparer.Ordinal);

    private static PrivacyRules.Facts Left(int monthsAgo, bool hold = false) => new(false, Today.AddMonths(-monthsAgo), hold, Today);

    private static Dictionary<string, PrivacyRules.PlanItem> Plan(IReadOnlyList<PrivacyRules.CategoryState> states, IReadOnlyDictionary<string, PrivacyRules.Period> periods, PrivacyRules.Facts facts, params string[] asked) =>
        PrivacyRules.Plan(states, asked, periods, facts).ToDictionary(i => i.Category, StringComparer.Ordinal);

    [Fact]
    public void Q2_GHR_05_a_kept_category_stays_with_its_reason_and_a_category_without_records_needs_nothing()
    {
        var plan = Plan([new(Payroll, 5, null), new(Contact, 0, null)], Periods(("contact", 6, "tenant")), Left(24));
        Assert.Equal(PrivacyRules.Kept, plan["payroll"].Outcome);
        Assert.Equal("privacy.keep.payroll", plan["payroll"].Reason);
        Assert.Equal(PrivacyRules.Nothing, plan["contact"].Outcome);
    }

    [Fact]
    public void FR_HRM_PRV_04_nothing_is_erased_while_the_person_is_employed_a_file_is_held_or_no_period_is_set()
    {
        var periods = Periods(("contact", 6, "tenant"), ("identity", 6, "tenant"), ("payroll", 6, "tenant"));
        Assert.Equal(PrivacyRules.ActiveEmployment, Plan(States(), periods, new PrivacyRules.Facts(true, null, false, Today))["contact"].Reason);
        Assert.Equal(PrivacyRules.LegalHold, Plan(States(), periods, Left(24, hold: true))["contact"].Reason); // KRN-DOC-04: a hold stops every category
        Assert.Equal(PrivacyRules.RetentionNotSet, Plan(States(), Periods(), Left(240))["contact"].Reason);
        Assert.Equal("privacy.blocked.active_user", Plan(States(accountBlock: "privacy.blocked.active_user"), periods, Left(24))["account"].Reason); // the module's own block
    }

    [Fact]
    public void FR_HRM_PRV_04_a_period_still_running_refuses_with_its_end_and_an_ended_one_allows()
    {
        var periods = Periods(("contact", 12, "tenant"));
        var running = Plan(States(), periods, Left(6))["contact"];
        Assert.Equal(PrivacyRules.Refused, running.Outcome);
        Assert.Equal(PrivacyRules.RetentionRunning, running.Reason);
        Assert.Equal(Today.AddMonths(-6).AddMonths(12), running.RetainUntil);
        Assert.Equal(PrivacyRules.Allowed, Plan(States(), periods, Left(13))["contact"].Outcome);
        Assert.Equal(PrivacyRules.Refused, Plan(States(), periods, new PrivacyRules.Facts(false, Today.AddMonths(-12), false, Today))["contact"].Outcome); // the last day is still kept
    }

    [Fact]
    public void Q3_an_unset_category_takes_the_longest_period_set_with_warnings_and_a_pack_value_is_not_flagged_unvalidated()
    {
        var periods = Periods(("contact", 6, "tenant"), ("payroll", 120, "tenant"));
        var (months, warnings) = PrivacyRules.PeriodOf("identity", periods);
        Assert.Equal(120, months);
        Assert.Equal([PrivacyRules.RetentionFallback, PrivacyRules.RetentionUnvalidated], warnings);
        Assert.Equal([PrivacyRules.RetentionUnvalidated], PrivacyRules.PeriodOf("contact", periods).Warnings);
        Assert.Empty(PrivacyRules.PeriodOf("contact", Periods(("contact", 6, "pack"))).Warnings);
        Assert.Null(PrivacyRules.PeriodOf("contact", Periods(("contact", 0, "product"))).Months);
    }

    [Fact]
    public void Q2_GHR_05_the_identity_waits_until_every_record_that_must_stay_attributable_is_past_its_own_period()
    {
        var periods = Periods(("identity", 6, "tenant"), ("contact", 6, "tenant"), ("payroll", 120, "tenant"));
        var plan = Plan(States(), periods, Left(24));
        Assert.Equal(PrivacyRules.Allowed, plan["contact"].Outcome);
        Assert.Equal(PrivacyRules.KeptRecordsRunning, plan["identity"].Reason);
        Assert.Equal((null, null), (plan["identity"].Until, plan["identity"].RetainUntil)); // S1.93 (R-2844): whichever records wait, neither they nor a day are named
        Assert.Equal(PrivacyRules.KeptRecordsRunning, plan["account"].Reason); // the kernel's account follows the identity
        Assert.Equal(PrivacyRules.Kept, plan["talent"].Outcome); // talent does not hold the identity back

        var later = Plan(States(), periods, Left(121));
        Assert.Equal(PrivacyRules.Allowed, later["identity"].Outcome);
        Assert.Equal(PrivacyRules.Allowed, later["account"].Outcome);
    }

    [Fact]
    public void Q2_review_finding_4_a_user_who_can_still_sign_in_holds_back_the_whole_identity_group_but_not_the_other_categories()
    {
        var periods = Periods(("identity", 6, "tenant"), ("contact", 6, "tenant"), ("payroll", 6, "tenant"));
        var plan = Plan(States(accountBlock: "privacy.blocked.active_user"), periods, Left(24));
        Assert.Equal("privacy.blocked.active_user", plan["identity"].Reason);
        Assert.Equal("privacy.blocked.active_user", plan["account"].Reason);
        Assert.Equal(PrivacyRules.Allowed, plan["contact"].Outcome);
        Assert.Equal(PrivacyRules.Allowed, Plan(States(), periods, Left(24))["identity"].Outcome);
    }

    [Fact]
    public void Q2_asking_for_the_identity_brings_every_category_that_follows_it_and_no_category_asked_means_all()
    {
        Assert.Equal(["identity", "account"], PrivacyRules.Requested(States(), ["identity"]).Select(s => s.Category.Code));
        Assert.Equal(["contact"], PrivacyRules.Requested(States(), ["contact"]).Select(s => s.Category.Code));
        Assert.Equal(5, PrivacyRules.Requested(States(), None).Count);
        Assert.Equal(["contact"], PrivacyRules.AllowedCategories(PrivacyRules.Plan(States(), ["contact"], Periods(("contact", 1, "pack")), Left(2))));
    }

    [Fact]
    public void GHR_05_states_add_up_the_modules_holdings_and_keep_a_module_s_block()
    {
        var states = PrivacyRules.States([Contact, Account], [new("contact", 2), new("contact", 1), new("account", 1, "privacy.blocked.active_user")]);
        Assert.Equal(3, states.Single(s => s.Category.Code == "contact").Records);
        Assert.Equal("privacy.blocked.active_user", states.Single(s => s.Category.Code == "account").Blocked);
    }

    [Fact]
    public void S153a_permissions_texts_roles_routes_job_and_settings_are_in_place()
    {
        var root = RepoRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var codes = JsonDocument.Parse(Read("src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")).RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(PrivacyPermissions.HandWritten, c => Assert.Contains(c, codes));
        string[] categories = ["identity", "contact", "family", "qualifications", "documents", "requests", "employment", "time", "payroll", "talent", "account", "audit_values", "security_log", "decisions"];
        foreach (var lang in new[] { "en", "ur" })
        {
            var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(Read($"src/Modules/Hrm/Erp.Hrm.Contracts/Privacy/Localization/privacy.{lang}.json"))!;
            Assert.All(PrivacyPermissions.HandWritten, c => Assert.True(texts.ContainsKey("permissions." + c), c));
            foreach (var key in new[] { PrivacyRules.ActiveEmployment, PrivacyRules.LegalHold, PrivacyRules.RetentionRunning, PrivacyRules.RetentionNotSet, PrivacyRules.KeptRecordsRunning,
                PrivacyRules.RetentionFallback, PrivacyRules.RetentionUnvalidated, PrivacyRules.ReasonRequired, PrivacyRules.TextTooLong, PrivacyRules.UnknownCategory, PrivacyRules.NothingAllowed,
                PrivacyRules.NotApproved, PrivacyRules.Pending, PrivacyRules.OwnRequest, PrivacyRules.ReceivedInFuture, PersonalDataWithheld.Secret, PersonalDataWithheld.LookupCode,
                PersonalDataWithheld.OtherPerson, PersonalDataWithheld.Restricted, "privacy.blocked.active_user" }
                .Concat(categories.Select(c => "privacy.category." + c))
                .Concat(["privacy.keep.employment", "privacy.keep.time", "privacy.keep.payroll", "privacy.keep.talent", "privacy.keep.security_log", "privacy.keep.decisions"]))
            {
                Assert.True(texts.TryGetValue(key, out var text) && text.Length > 0, lang + " " + key);
            }
        }

        var roles = JsonDocument.Parse(Read("src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")).RootElement.GetProperty("roles").EnumerateArray().ToList();
        List<string> Held(string role) => [.. roles.Single(r => r.GetProperty("code").GetString() == role).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.Contains(PrivacyPermissions.Manage, Held("hr_admin"));
        Assert.DoesNotContain(PrivacyPermissions.Manage, Held("employee"));
        Assert.DoesNotContain(PrivacyPermissions.Manage, Held("line_manager"));

        var flows = JsonDocument.Parse(Read("src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")).RootElement.GetProperty("document_types").EnumerateArray().ToList();
        foreach (var code in new[] { PrivacyFlows.Access, PrivacyFlows.Erasure })
        {
            var type = flows.Single(t => t.GetProperty("code").GetString() == code);
            Assert.True(type.GetProperty("requires_approval").GetBoolean()); // FR-XM-32: never auto-approved
            Assert.Equal("employee", type.GetProperty("subject_fields")[0].GetString()); // the person never decides
        }

        var jobs = JsonDocument.Parse(Read("src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/jobs.json")).RootElement.GetProperty("jobs").EnumerateArray();
        Assert.Contains(jobs, j => j.GetProperty("code").GetString() == PrivacyFlows.PurgeJob);

        // No retention period has a default (AS-4): each is 0 (not set) and waits for a second person when changed.
        var settings = Read("src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml");
        foreach (var key in new[] { "identity", "contact", "family", "qualifications", "documents", "requests", "employment", "time", "payroll" })
        {
            var at = settings.IndexOf("- key: hrm.privacy.retention." + key + "\n", StringComparison.Ordinal);
            Assert.True(at >= 0, key);
            var block = settings[at..settings.IndexOf("  - key:", at + 10, StringComparison.Ordinal)];
            Assert.Contains("default: 0\n", block, StringComparison.Ordinal);
            Assert.Contains("requires_approval: true", block, StringComparison.Ordinal);
            Assert.Contains("layers: [pack, tenant, company]", block, StringComparison.Ordinal);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
