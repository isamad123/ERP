#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Text.Json;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;

namespace Erp.UnitTests.Performance;

/// <summary>Slice S1.49b (reviews): which types are anonymous, the minimum number of respondents, the combined result of an anonymous group, the final rating, the outcome bands and eligibility; permissions, texts, roles, route, event and setting.</summary>
public sealed class ReviewUnitTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static FormSchemaDocument Schema()
    {
        var (schema, issues) = FormRules.ParseSchema(Json("""
            {"scales":[{"code":"five","name":{"en":"Five"},"min":1,"max":5}],
             "blocks":[
               {"id":"s_self","kind":"section","label":{"en":"Self"},"access":["employee"]},
               {"id":"self_notes","kind":"long_text","label":{"en":"Notes"}},
               {"id":"s_mgr","kind":"section","label":{"en":"Assessment"},"access":["manager"]},
               {"id":"c_quality","kind":"competency","label":{"en":"Quality"},"scale":"five","weight":3},
               {"id":"c_team","kind":"competency","label":{"en":"Team"},"scale":"five","weight":1},
               {"id":"would_again","kind":"yes_no","label":{"en":"Again"}},
               {"id":"feedback","kind":"long_text","label":{"en":"Feedback"}}]}
            """));
        Assert.Empty(issues);
        return schema!;
    }

    [Theory]
    [InlineData("self", false)]
    [InlineData("manager", false)]
    [InlineData("skip_level", false)]
    [InlineData("peer", true)]
    [InlineData("360", true)]
    public void FR_HRM_PRF_04_peer_and_360_answers_are_anonymous_and_the_others_are_named(string type, bool anonymous)
    {
        Assert.Equal(anonymous, ReviewRules.IsAnonymous(type));
        Assert.Equal(type == "self" ? FormRoles.Employee : FormRoles.Manager, ReviewRules.RoleOf(type));
        Assert.Contains(type, ReviewRules.Types);
    }

    [Theory]
    [InlineData(0, 0, false)] // not set: never shown
    [InlineData(10, 0, false)]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, true)]
    [InlineData(1, 1, false)] // a minimum of one is not anonymous: the floor is two people
    [InlineData(2, 1, true)]
    [InlineData(1, 3, false)]
    [InlineData(0, 3, false)]
    public void FR_HRM_PRF_04_anonymous_answers_need_the_minimum_and_never_fewer_than_two_people(int answered, int minimum, bool shown) =>
        Assert.Equal(shown, ReviewRules.MinimumMet(answered, minimum));

    [Theory]
    [InlineData("submitted submitted submitted", 3, true, 3)]
    [InlineData("submitted submitted submitted declined cancelled", 3, true, 4)]
    [InlineData("submitted submitted submitted pending", 3, false, 4)] // enough have answered, one is still asked
    [InlineData("submitted submitted submitted proposed", 3, false, 3)] // a proposal may still bring an answer
    [InlineData("submitted submitted submitted something_new", 3, false, 3)] // a status nobody thought of counts as open
    [InlineData("submitted submitted declined", 3, false, null)] // all finished, too few: the number invited is not said either
    [InlineData("submitted cancelled cancelled", 2, false, null)]
    [InlineData("submitted submitted submitted", 0, false, null)] // no smallest number set
    [InlineData("", 2, false, 0)] // nobody was ever asked: that is no secret (R-3586)
    public void R3571_FR_HRM_PRF_04_a_combined_result_opens_when_nobody_is_still_asked_and_no_number_gives_the_answers_away(string statuses, int minimum, bool shown, int? invited)
    {
        var all = statuses.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(shown, ReviewRules.CombinedShown(all.Any(ReviewRules.StillAsked), all.Count(s => s == "submitted"), minimum));
        Assert.Equal(invited, ReviewRules.InvitedShown(all, minimum));

        // R-3557: exactly while the combined result is shown the group is complete; a named kind never is.
        Assert.Equal(shown, ReviewRules.GroupIsComplete("peer", all, minimum));
        Assert.Equal(shown, ReviewRules.GroupIsComplete("360", all, minimum));
        Assert.False(ReviewRules.GroupIsComplete("manager", all, minimum));
        Assert.True(ReviewRules.GroupIsComplete("peer", all, minimum, DateTimeOffset.UnixEpoch));
        Assert.False(ReviewRules.GroupIsComplete("manager", all, minimum, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void FR_HRM_PRF_04_the_combined_result_averages_in_decimal_counts_choices_and_keeps_comments_without_names_or_order()
    {
        var schema = Schema();
        JsonElement[] answers =
        [
            Json("""{"c_quality":{"rating":3,"comment":"zebra"},"c_team":{"rating":4},"would_again":true,"feedback":"Second words"}"""),
            Json("""{"c_quality":{"rating":4},"c_team":{"rating":4},"would_again":false,"feedback":"First words"}"""),
            Json("""{"c_quality":{"rating":4,"comment":"alpha"},"c_team":{"rating":5},"would_again":true,"self_notes":"not mine"}"""),
        ];
        decimal?[] scores = [3.25m, 4m, 4.25m];
        var aggregate = ReviewRules.Aggregate(schema, answers, scores);
        Assert.Equal(3, aggregate.Count);
        Assert.Equal(3.8333m, aggregate.AverageScore); // (3.25 + 4 + 4.25) / 3, four places
        var quality = aggregate.Blocks.Single(b => b.BlockId == "c_quality");
        Assert.Equal(3, quality.Count);
        Assert.Equal(3.6667m, quality.Average);
        Assert.Equal(4.3333m, aggregate.Blocks.Single(b => b.BlockId == "c_team").Average);
        Assert.Equal(2, aggregate.Blocks.Single(b => b.BlockId == "would_again").Counts!["yes"]);
        Assert.Equal(1, aggregate.Blocks.Single(b => b.BlockId == "would_again").Counts!["no"]);

        // Comments are listed by question and text, whatever the order they arrived in: a reader cannot tell which came first or from whom; the employee's own section is not part of it.
        Assert.Equal(["c_quality:alpha", "c_quality:zebra", "feedback:First words", "feedback:Second words"], aggregate.Comments.Select(c => c.BlockId + ":" + c.Text).ToArray());
        var reversed = ReviewRules.Aggregate(schema, [.. answers.Reverse()], [.. scores.Reverse()]);
        Assert.Equal(aggregate.Comments, reversed.Comments);
        Assert.Equal(aggregate.AverageScore, reversed.AverageScore);
        // X3 (R-3351): the whole answer is the same for every order the three could stand in, so nothing repeats from one reading to the next that tells one author from another.
        var first = JsonSerializer.Serialize(aggregate);
        foreach (var order in new int[][] { [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0] })
        {
            Assert.Equal(first, JsonSerializer.Serialize(ReviewRules.Aggregate(schema, [.. order.Select(i => answers[i])], [.. order.Select(i => scores[i])])));
        }

        Assert.DoesNotContain(aggregate.Blocks, b => b.BlockId == "self_notes");
        Assert.DoesNotContain(aggregate.Comments, c => c.Text == "not mine");
    }

    [Fact]
    public void FR_HRM_PRF_04_a_group_with_no_score_has_no_average()
    {
        var aggregate = ReviewRules.Aggregate(Schema(), [Json("""{"feedback":"Only words"}""")], [null]);
        Assert.Null(aggregate.AverageScore);
        Assert.Null(aggregate.Blocks.Single(b => b.BlockId == "c_quality").Average);
    }

    [Theory]
    [InlineData("not_started", "self", "self_review")]
    [InlineData("goals_set", "manager", "manager_review")]
    [InlineData("manager_review", "self", "manager_review")] // never back
    [InlineData("signed_off", "manager", "signed_off")]
    [InlineData("self_review", "peer", "self_review")]
    [InlineData("excluded", "self", "excluded")]
    public void FR_HRM_PRF_04_a_submitted_review_moves_the_participant_forward_and_never_back(string from, string type, string expected) =>
        Assert.Equal(expected, ReviewRules.StatusAfterSubmit(from, type));

    [Theory]
    [InlineData("4.25", 4, "4")]
    [InlineData("4.5", 5, "5")] // half away from zero
    [InlineData("0.4", 1, "1")] // kept inside the scale
    [InlineData("7", 5, "5")]
    public void FR_HRM_PRF_09_the_final_rating_is_the_score_rounded_to_the_forms_scale(string score, int max, string expected) =>
        Assert.Equal(expected, ReviewRules.FinalRating(decimal.Parse(score, System.Globalization.CultureInfo.InvariantCulture), new FormScale("five", new Dictionary<string, string>(), 1, max)));

    [Fact]
    public void FR_HRM_PRF_09_the_rating_scale_is_that_of_the_first_weighted_competency_the_manager_answers() =>
        Assert.Equal("five", ReviewRules.RatingScale(Schema())!.Code);

    [Fact]
    public void FR_HRM_PRF_09_outcome_bands_are_the_customers_data_checked_for_overlap_and_a_score_without_a_band_suggests_nothing()
    {
        var (bands, error) = ReviewRules.ParseOutcomeRules(Json("""[{"minScore":4,"maxScore":5,"suggestion":"increment"},{"minScore":"1","maxScore":3.99,"suggestion":"none"},{"minScore":3.995,"maxScore":3.999,"suggestion":"bonus"}]"""));
        Assert.Null(error);
        Assert.Equal(3, bands!.Count);
        Assert.Equal("increment", ReviewRules.SuggestionFor(4m, bands));
        Assert.Equal("increment", ReviewRules.SuggestionFor(5m, bands));
        Assert.Equal("none", ReviewRules.SuggestionFor(3.99m, bands));
        Assert.Equal("bonus", ReviewRules.SuggestionFor(3.997m, bands));
        Assert.Equal("none", ReviewRules.SuggestionFor(0.5m, bands)); // below every band
        Assert.Empty(ReviewRules.ParseOutcomeRules(null).Bands!);
        Assert.Empty(ReviewRules.ParseOutcomeRules(Json("[]")).Bands!);
        Assert.Equal("none", ReviewRules.SuggestionFor(4m, []));

        foreach (var broken in new[]
        {
            """[{"minScore":1,"maxScore":3,"suggestion":"none"},{"minScore":3,"maxScore":5,"suggestion":"increment"}]""", // overlap at 3
            """[{"minScore":5,"maxScore":1,"suggestion":"increment"}]""", // min above max
            """[{"minScore":1,"maxScore":5,"suggestion":"raise"}]""", // unknown suggestion
            """[{"minScore":"abc","maxScore":5,"suggestion":"bonus"}]""",
            """{"minScore":1}""",
            """[{"maxScore":5,"suggestion":"bonus"}]""",
        })
        {
            Assert.Equal(ReviewRules.OutcomeRulesInvalid, ReviewRules.ParseOutcomeRules(Json(broken)).Error);
        }

        Assert.Equal(ReviewRules.OutcomeRulesInvalid, ReviewRules.ParseOutcomeRules(Json("[" + string.Join(",", Enumerable.Range(0, 21).Select(i => $$"""{"minScore":{{i * 2}},"maxScore":{{i * 2 + 1}},"suggestion":"bonus"}""")) + "]")).Error);
    }

    [Theory]
    [InlineData("active", "increment", true, null)]
    [InlineData("on_notice", "increment", false, ReviewRules.NotEligibleLeft)]
    [InlineData("separated", "bonus", false, ReviewRules.NotEligibleLeft)]
    [InlineData("active", "none", false, ReviewRules.NotEligibleNoSuggestion)]
    public void FR_HRM_PRF_09_eligibility_needs_a_person_in_service_and_a_suggestion(string status, string suggestion, bool eligible, string? reason) =>
        Assert.Equal((eligible, reason), ReviewRules.Eligibility(status, suggestion));

    [Fact]
    public void FR_HRM_PRF_04_the_hand_written_permissions_are_in_the_manifest_the_roles_and_both_languages()
    {
        var root = RepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var codes = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(ReviewPermissions.HandWritten, c => Assert.Contains(c, codes));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Performance/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "performance.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "performance.ur.json")))!;
        Assert.All(ReviewPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));

        var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json"))).RootElement.GetProperty("roles").EnumerateArray()
            .ToDictionary(r => r.GetProperty("code").GetString()!, r => r.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        // Every employee proposes peers for themself, answers the reviews asked of them and acknowledges their own signed-off review; they never sign off, never read outcomes.
        Assert.Contains(ReviewPermissions.ManageAssignments, roles["employee"]);
        Assert.Contains(ReviewPermissions.Respond, roles["employee"]);
        Assert.Contains(ReviewPermissions.Acknowledge, roles["employee"]);
        Assert.DoesNotContain(ReviewPermissions.RequestSignoff, roles["employee"]);
        Assert.DoesNotContain(ReviewPermissions.ReadOutcomes, roles["employee"]);
        Assert.Contains(ReviewPermissions.RequestSignoff, roles["line_manager"]);
        Assert.DoesNotContain(ReviewPermissions.Acknowledge, roles["line_manager"]);
        Assert.DoesNotContain(ReviewPermissions.ReadOutcomes, roles["line_manager"]);
        Assert.Contains(ReviewPermissions.ReadOutcomes, roles["hr_admin"]);
        // The generated reads of the two closed tables are in no role: who rated is never listed (CR-113).
        Assert.All(roles.Values, r => Assert.DoesNotContain("hrm.review_assignments.read", r));
        Assert.All(roles.Values, r => Assert.DoesNotContain("hrm.form_responses.read", r));
    }

    [Fact]
    public void FR_XM_32_the_sign_off_route_ends_with_hr_and_follows_the_person_reviewed_so_they_never_decide_it()
    {
        var root = RepoRoot();
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        var type = doc.RootElement.GetProperty("document_types").EnumerateArray().Single(t => t.GetProperty("code").GetString() == ReviewEvents.SignoffDocumentType);
        var steps = type.GetProperty("default_route").GetProperty("steps").EnumerateArray().ToList();
        Assert.Single(steps);
        Assert.Equal("hr_admin", steps[0].GetProperty("approver").GetProperty("role").GetString());
        Assert.Equal("employee", type.GetProperty("subject_fields")[0].GetString());
        Assert.Equal("employment", type.GetProperty("subject_employment_field").GetString());
    }

    [Fact]
    public void FR_HRM_PRF_09_the_completed_event_the_minimum_setting_and_every_error_text_are_declared()
    {
        var root = RepoRoot();
        var events = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/notification-events.json")));
        var completed = events.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == ReviewEvents.Completed);
        // The notice names no rating: it only tells the person their review is signed off.
        Assert.DoesNotContain("rating", completed.GetProperty("texts").GetProperty("en").GetProperty("body").GetString()!, StringComparison.OrdinalIgnoreCase);
        var settings = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml"));
        Assert.Contains("key: hrm.prf.min_respondents", settings, StringComparison.Ordinal);
        var section = settings[settings.IndexOf("key: hrm.prf.min_respondents", StringComparison.Ordinal)..];
        Assert.Contains("default: 0", section[..400], StringComparison.Ordinal); // no number is filled in for the customer

        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Performance/Localization/performance.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Performance/Localization/performance.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        var keys = typeof(ReviewRules).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!).Where(v => v.StartsWith("errors.", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(keys);
        Assert.All(keys, k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
    }

    /// <summary>B162 (G34, R-3872): the review's own rating is read by its exact score; a calibrated one by the rating itself; a rating that is no number keeps the score's suggestion.</summary>
    [Theory]
    [InlineData(3.6, "4", "4", "none")]
    [InlineData(3.6, "4", "3", "none")]
    [InlineData(3.6, "4", "5", "increment")]
    [InlineData(4.2, "4", "3", "none")]
    [InlineData(4.2, "4", "4", "increment")]
    [InlineData(4.2, "4", "Exceptional", "increment")]
    public void G34_FR_HRM_PRF_09_after_a_calibration_the_suggestion_is_read_at_the_rating_in_force(double score, string own, string inForce, string suggestion) =>
        Assert.Equal(suggestion, ReviewRules.SuggestionInForce((decimal)score, own, inForce, [new OutcomeBand(1m, 3.99m, "none"), new OutcomeBand(4m, 5m, "increment")]));

    /// <summary>B156 (G34, R-3868): the reminder of a review stands in the days before its deadline; on the day itself and after it the notice of the phase speaks.</summary>
    [Fact]
    public void G34_FR_HRM_PRF_01_a_review_is_reminded_on_the_days_set_before_its_deadline_and_never_twice_for_one_stage()
    {
        var due = new DateOnly(2032, 3, 20);
        var leads = ReviewRules.Leads(["7", "2"]);
        Assert.Null(ReviewRules.ReminderOn(due, due.AddDays(-8), leads));
        Assert.Equal("before:7", ReviewRules.ReminderOn(due, due.AddDays(-7), leads));
        Assert.Equal("before:7", ReviewRules.ReminderOn(due, due.AddDays(-3), leads)); // a day the job did not run is made up for
        Assert.Equal("before:2", ReviewRules.ReminderOn(due, due.AddDays(-1), leads));
        Assert.Null(ReviewRules.ReminderOn(due, due, leads));
        Assert.Null(ReviewRules.ReminderOn(null, due, leads));
        Assert.Null(ReviewRules.ReminderOn(due, due.AddDays(-1), []));
        Assert.True(ReviewRules.IsNewReminder("before:7", null, leads));
        Assert.False(ReviewRules.IsNewReminder("before:7", "before:7", leads));
        Assert.True(ReviewRules.IsNewReminder("before:2", "before:7", leads));
        Assert.False(ReviewRules.IsNewReminder(null, "before:7", leads));
        Assert.Equal(("self_review", "manager_review", "manager_review"), (ReviewRules.PhaseOf("self"), ReviewRules.PhaseOf("manager"), ReviewRules.PhaseOf("peer")));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
