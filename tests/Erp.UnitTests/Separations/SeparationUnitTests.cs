using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Kernel.Infrastructure.Workflow;

namespace Erp.UnitTests.Separations;

/// <summary>The pure rules of separations and the probation outcome (slice S1.25b; FR-HRM-ONB-03, -06, -12, -14): notice bands, last working day and shortfall, proposed letters, proposal checks, texts and manifests.</summary>
public sealed class SeparationUnitTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Erp.sln");
    }

    [Fact]
    public void S171c_R_1743_the_leavers_counts_are_by_kind_without_the_requests_others_raised_about_them()
    {
        static SeparationOpenItem Item(string source, string titleKey) => new(source, Guid.NewGuid().ToString(), titleKey, null, null, null, true);
        var counts = MyExitRules.Counts([Item("loans", "loan"), Item("loans", "loan"), Item("approval", "task"), Item("approval", "request"), Item("asset_custody", "asset")], "approval", "request");
        Assert.Equal(new Dictionary<string, int> { ["approvals"] = 1, ["assets"] = 1, ["loans"] = 2 }, counts.ToDictionary(c => c.Key, c => c.Value));
        Assert.Empty(MyExitRules.Counts([Item("approval", "request")], "approval", "request"));
    }

    /// <summary>The coordinator's ruling on review finding H2 (R-1751): every other document type tells the people a request is about, as before; leaving the key out means exactly that.</summary>
    [Fact]
    public void S171c_R_1751_only_separations_and_probation_reviews_keep_the_outcome_from_the_person_they_are_about()
    {
        var types = WorkflowManifest.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        Assert.True(types.Count > 30);
        Assert.Equal(["hrm.probation_review", "hrm.separation"], types.Where(t => !t.TellSubjects).Select(t => t.Code).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("resignation", true, "submitted", true)]
    [InlineData("resignation", true, "rejected", true)]
    [InlineData("resignation", false, "submitted", false)]
    [InlineData("termination", true, "submitted", false)]
    [InlineData("termination", false, "rejected", false)]
    [InlineData("termination", false, "withdrawn", false)]
    [InlineData("termination", false, "accepted", true)]
    [InlineData("death", false, "completed", true)]
    public void S171c_R_1748_a_person_is_shown_what_they_sent_and_what_was_accepted(string kind, bool byPerson, string status, bool shown)
    {
        var person = Guid.NewGuid();
        Assert.Equal(shown, MyExitRules.Shown(MyExitRules.SentByPerson(kind, byPerson ? person : Guid.NewGuid(), person), status));
        Assert.False(MyExitRules.SentByPerson(kind, null, null));
    }

    /// <summary>A notice policy with the given bands (service months from, days); the numbers are the test's own, never a rule of the product.</summary>
    private static PolicyMatch Notice(params (int From, int Days)[] bands)
    {
        var json = JsonSerializer.Serialize(new { bands = bands.Select(b => new { serviceMonthsFrom = b.From, days = b.Days }) });
        return new PolicyMatch(Guid.NewGuid(), "notice", new Dictionary<string, string>(), Guid.NewGuid(), 1, new DateOnly(2026, 1, 1), null, JsonDocument.Parse(json).RootElement.Clone(), "company", Guid.NewGuid(), 1);
    }

    [Fact]
    public void FR_HRM_ONB_03_notice_days_come_from_the_band_of_the_length_of_service_and_nothing_without_a_policy()
    {
        var policy = Notice((0, 7), (6, 30), (60, 60));
        Assert.Equal(7, SeparationRules.NoticeDays(policy, 0));
        Assert.Equal(7, SeparationRules.NoticeDays(policy, 5));
        Assert.Equal(30, SeparationRules.NoticeDays(policy, 6));
        Assert.Equal(30, SeparationRules.NoticeDays(policy, 59));
        Assert.Equal(60, SeparationRules.NoticeDays(policy, 240));
        Assert.Null(SeparationRules.NoticeDays(null, 12)); // no policy: no number is invented (AS-4)
        Assert.Null(SeparationRules.NoticeDays(Notice((12, 30)), 3)); // the policy has no band for such short service
    }

    [Fact]
    public void FR_HRM_ONB_03_service_months_count_whole_months_by_the_day_of_the_month()
    {
        Assert.Equal(0, SeparationRules.ServiceMonths(new DateOnly(2026, 1, 15), new DateOnly(2026, 2, 14)));
        Assert.Equal(1, SeparationRules.ServiceMonths(new DateOnly(2026, 1, 15), new DateOnly(2026, 2, 15)));
        Assert.Equal(13, SeparationRules.ServiceMonths(new DateOnly(2025, 1, 31), new DateOnly(2026, 2, 28)) + 1);
        Assert.Equal(0, SeparationRules.ServiceMonths(new DateOnly(2026, 5, 1), new DateOnly(2026, 4, 1)));
    }

    [Fact]
    public void FR_HRM_ONB_14_leaving_after_twenty_days_on_a_thirty_day_notice_records_a_ten_day_shortfall()
    {
        var submitted = new DateOnly(2026, 3, 2);
        var early = SeparationRules.Plan(submitted, 30, submitted.AddDays(20));
        Assert.Equal(submitted.AddDays(30), early.FullNoticeDay);
        Assert.Equal(submitted.AddDays(20), early.LastWorkingDay);
        Assert.Equal(10, early.ShortfallDays);

        var plain = SeparationRules.Plan(submitted, 30, null);
        Assert.Equal(submitted.AddDays(30), plain.LastWorkingDay);
        Assert.Null(plain.ShortfallDays);

        var later = SeparationRules.Plan(submitted, 30, submitted.AddDays(45));
        Assert.Equal(submitted.AddDays(45), later.LastWorkingDay);
        Assert.Null(later.ShortfallDays); // asking for a later day records no shortfall

        Assert.Equal(submitted, SeparationRules.Plan(submitted, 0, null).LastWorkingDay);
    }

    [Fact]
    public void FR_HRM_ONB_06_every_kind_has_its_letters_and_death_has_none()
    {
        Assert.Equal(["resignation_acceptance", "relieving", "experience"], SeparationRules.ProposedLetters("resignation"));
        Assert.Equal(["relieving", "experience"], SeparationRules.ProposedLetters("retirement"));
        Assert.Equal(["relieving", "experience"], SeparationRules.ProposedLetters("termination"));
        Assert.Equal(["relieving"], SeparationRules.ProposedLetters("absconding"));
        Assert.Empty(SeparationRules.ProposedLetters("death"));
        Assert.All(SeparationStatuses.Kinds, k => Assert.NotNull(SeparationRules.ProposedLetters(k)));
        Assert.True(SeparationRules.IsOpen("submitted") && SeparationRules.IsOpen("accepted"));
        Assert.False(SeparationRules.IsOpen("completed") || SeparationRules.IsOpen("withdrawn") || SeparationRules.IsOpen("rejected"));
    }

    [Fact]
    public void FR_HRM_ONB_12_a_probation_proposal_needs_a_known_outcome_a_later_end_for_an_extension_within_the_policy_and_comments_for_not_confirm()
    {
        var end = new DateOnly(2026, 6, 30);
        Assert.Empty(SeparationRules.CheckProposal(new ProbationProposal("confirm", null, null, null), end, null));
        Assert.Contains("outcome", SeparationRules.CheckProposal(new ProbationProposal("promote", null, null, null), end, null).Keys);
        Assert.Contains("outcome", SeparationRules.CheckProposal(new ProbationProposal(null, null, null, null), end, null).Keys);

        // Extend: a date after the current end, at most the policy's months later (no limit when the policy gives none).
        Assert.Contains("extendTo", SeparationRules.CheckProposal(new ProbationProposal("extend", null, null, null), end, null).Keys);
        Assert.Contains("extendTo", SeparationRules.CheckProposal(new ProbationProposal("extend", end, null, null), end, null).Keys);
        Assert.Empty(SeparationRules.CheckProposal(new ProbationProposal("extend", end.AddMonths(2), "Needs more time", null), end, 3));
        Assert.Empty(SeparationRules.CheckProposal(new ProbationProposal("extend", end.AddMonths(2), null, null), end, 2));
        Assert.Contains("extendTo", SeparationRules.CheckProposal(new ProbationProposal("extend", end.AddMonths(2).AddDays(1), null, null), end, 2).Keys);
        Assert.Contains("extendTo", SeparationRules.CheckProposal(new ProbationProposal("extend", end.AddDays(1), null, null), end, 0).Keys);
        Assert.Empty(SeparationRules.CheckProposal(new ProbationProposal("extend", end.AddYears(2), null, null), end, null));

        Assert.Contains("comments", SeparationRules.CheckProposal(new ProbationProposal("not_confirm", null, " ", null), end, null).Keys);
        Assert.Empty(SeparationRules.CheckProposal(new ProbationProposal("not_confirm", null, "Targets missed", null), end, null));
        Assert.Contains("comments", SeparationRules.CheckProposal(new ProbationProposal("confirm", null, new string('x', SeparationRules.MostNote + 1), null), end, null).Keys);
    }

    [Fact]
    public void FR_HRM_ONB_03_every_separation_text_is_in_english_and_urdu_and_the_declared_permissions_events_job_routes_and_roles_exist()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Separations/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "separations.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "separations.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var sources = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal));
        var used = sources.SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.separations\\.[a-z_]+|hrm\\.separation\\.(?:open|detail)\\.[a-z_]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
        Assert.All(SeparationPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));

        var access = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");
        var declared = File.ReadAllText(Path.Combine(access, "permissions.json"));
        Assert.All(SeparationPermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));

        using var catalogue = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "notification-events.json")));
        foreach (var code in new[] { SeparationEvents.Submitted, SeparationEvents.Accepted, SeparationEvents.Closed, SeparationEvents.HandoverNeeded, SeparationEvents.Completed, SeparationEvents.ProbationProposed })
        {
            var entry = catalogue.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == code);
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("texts").GetProperty("en").GetProperty("title").GetString()));
            Assert.Matches(@"\p{IsArabic}", entry.GetProperty("texts").GetProperty("ur").GetProperty("title").GetString()!);
        }

        Assert.Contains("\"" + SeparationEvents.CompletionJob + "\"", File.ReadAllText(Path.Combine(access, "jobs.json")), StringComparison.Ordinal);

        // The two document types: the employee (the subject) never decides; the separation's first step is the line manager when the document says so, then HR.
        using var workflow = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "workflow.json")));
        var types = workflow.RootElement.GetProperty("document_types").EnumerateArray().ToDictionary(d => d.GetProperty("code").GetString()!);
        var separation = types[SeparationEvents.DocumentType];
        Assert.Equal("employee", separation.GetProperty("subject_fields")[0].GetString());
        var steps = separation.GetProperty("default_route").GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(["manager", "hr"], steps.Select(s => s.GetProperty("key").GetString()));
        Assert.Equal("manager_step", steps[0].GetProperty("condition").GetProperty("field").GetString());
        Assert.Equal("hr_admin", steps[1].GetProperty("approver").GetProperty("role").GetString());
        Assert.Equal("employee", types[SeparationEvents.ProbationDocumentType].GetProperty("subject_fields")[0].GetString());

        var settings = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml"));
        Assert.Contains("hrm.sep.recorded_exit_needs_approval", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_ONB_13_the_baseline_roles_hide_rehire_data_from_employees_and_managers_and_only_HR_record_exits()
    {
        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        JsonElement Role(string code) => roles.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code);
        string[] Of(string code) => [.. Role(code).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.Contains(SeparationPermissions.Submit, Of("employee"));
        Assert.Contains(SeparationPermissions.Read, Of("employee"));
        string[] hrOnly = [SeparationPermissions.Record, SeparationPermissions.ExitData, SeparationPermissions.Reverse, SeparationPermissions.ReverseApprove];
        Assert.All(hrOnly, p => Assert.Contains(p, Of("hr_admin")));
        Assert.All(hrOnly, p => Assert.DoesNotContain(p, Of("employee")));
        Assert.All(hrOnly, p => Assert.DoesNotContain(p, Of("line_manager")));
        Assert.Contains(SeparationPermissions.ProbationPropose, Of("line_manager"));
        Assert.DoesNotContain(SeparationPermissions.ProbationPropose, Of("employee"));
        Assert.Contains(SeparationPermissions.Read, Of("payroll_officer")); // payroll sees the clearance for the final settlement
        foreach (var code in new[] { "employee", "line_manager" })
        {
            Assert.Contains(Role(code).GetProperty("fields").EnumerateArray(), f => f.GetProperty("resource").GetString() == "hrm.separations" && f.GetProperty("field").GetString() == "class:restricted" && f.GetProperty("access").GetString() == "hidden");
        }
    }
}
