using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Recruitment;

namespace Erp.UnitTests.Recruitment;

/// <summary>
/// Pure rules of recruitment part b (slice S1.66b; FR-HRM-REC-04 to -07, BR-13): the actions a stage requires, automatic rejection that only fires on a known figure and
/// where switched on, scorecard weights and aggregates in exact decimal, the blind-scoring rule, the calendar file, and the local resume reader.
/// </summary>
[Trait("Requirement", "FR-HRM-REC-05")]
public sealed class PipelineUnitTests
{
    private static ApplicationFacts Facts(bool review = true, bool interview = false, int submitted = 0, int open = 0, bool assessment = false, bool check = false, decimal? average = null, decimal? fraction = null) =>
        new(review, interview, submitted, open, assessment, check, average, fraction);

    [Fact]
    public void FR_HRM_REC_05_a_stage_lists_what_is_still_missing_in_its_own_order()
    {
        var missing = PipelineRules.MissingActions([PipelineCodes.InterviewCompleted, PipelineCodes.ScorecardsSubmitted, PipelineCodes.AssessmentReceived], Facts(interview: false, submitted: 1, open: 1));
        Assert.Equal([PipelineCodes.InterviewCompleted, PipelineCodes.ScorecardsSubmitted, PipelineCodes.AssessmentReceived], missing);
        Assert.Empty(PipelineRules.MissingActions([PipelineCodes.InterviewCompleted, PipelineCodes.ScorecardsSubmitted], Facts(interview: true, submitted: 2, open: 0)));
        Assert.Empty(PipelineRules.MissingActions([], Facts()));
    }

    [Fact]
    public void FR_HRM_REC_05_no_scorecard_at_all_does_not_meet_scorecards_submitted()
    {
        Assert.Equal([PipelineCodes.ScorecardsSubmitted], PipelineRules.MissingActions([PipelineCodes.ScorecardsSubmitted], Facts(submitted: 0, open: 0)));
    }

    [Theory]
    [InlineData("screening", true)]
    [InlineData("phone-screen_2", true)]
    [InlineData("", false)]
    [InlineData("Screening", false)]
    [InlineData("1st", false)]
    [InlineData("a b", false)]
    public void FR_HRM_REC_05_stage_codes_are_short_lower_case_codes(string code, bool valid) => Assert.Equal(valid, PipelineRules.ValidCode(code));

    [Fact]
    public void FR_HRM_REC_05_a_stage_with_an_unknown_action_or_a_bad_rule_is_refused()
    {
        Assert.Empty(PipelineRules.CheckStage("screen", [PipelineCodes.InterviewCompleted], null));
        Assert.Contains("requiredActions", PipelineRules.CheckStage("screen", ["nonsense"], null));
        Assert.Contains("requiredActions", PipelineRules.CheckStage("screen", [PipelineCodes.InterviewCompleted, PipelineCodes.InterviewCompleted], null));
        using var good = JsonDocument.Parse("""{"metric":"assessment_score","op":"lt","value":0.5,"reasonCode":"below_threshold"}""");
        Assert.Empty(PipelineRules.CheckStage("screen", null, good.RootElement.Clone()));
        using var wrongMetric = JsonDocument.Parse("""{"metric":"salary","op":"lt","value":1}""");
        Assert.Contains("autoReject", PipelineRules.CheckStage("screen", null, wrongMetric.RootElement.Clone()));
        using var extra = JsonDocument.Parse("""{"metric":"assessment_score","op":"lt","value":1,"also":"x"}""");
        Assert.Contains("autoReject", PipelineRules.CheckStage("screen", null, extra.RootElement.Clone()));
    }

    [Fact]
    public void FR_HRM_REC_05_an_automatic_rule_fires_only_on_a_known_figure_below_its_limit()
    {
        using var rule = JsonDocument.Parse("""{"metric":"assessment_score","op":"lt","value":0.5,"reasonCode":"below_threshold"}""");
        var element = rule.RootElement.Clone();
        Assert.Null(PipelineRules.EvaluateAutoReject(element, Facts(fraction: null))); // nothing known yet: nothing fires
        Assert.Null(PipelineRules.EvaluateAutoReject(element, Facts(fraction: 0.5m))); // lt is strict
        var hit = PipelineRules.EvaluateAutoReject(element, Facts(fraction: 0.4999m));
        Assert.NotNull(hit);
        Assert.Equal((PipelineCodes.MetricAssessmentScore, "lt", 0.5m, 0.4999m, "below_threshold"), (hit.Metric, hit.Op, hit.Threshold, hit.Seen, hit.ReasonCode));
        Assert.Null(PipelineRules.EvaluateAutoReject(null, Facts(fraction: 0m)));
        using var lte = JsonDocument.Parse("""{"metric":"scorecard_average","op":"lte","value":2}""");
        Assert.NotNull(PipelineRules.EvaluateAutoReject(lte.RootElement.Clone(), Facts(average: 2m)));
        Assert.Null(PipelineRules.EvaluateAutoReject(lte.RootElement.Clone(), Facts(average: 2.0001m)));
    }

    [Fact]
    public void FR_HRM_REC_05_an_application_with_no_stage_stands_in_the_first_active_stage_and_moves_to_the_next()
    {
        var a = new StageRule(Guid.CreateVersion7(), "a", 1, [], null, true);
        var gone = new StageRule(Guid.CreateVersion7(), "x", 2, [], null, false);
        var b = new StageRule(Guid.CreateVersion7(), "b", 3, [], null, true);
        var c = new StageRule(Guid.CreateVersion7(), "c", 4, [], null, true);
        StageRule[] all = [c, gone, a, b];
        Assert.Equal(a.Id, PipelineRules.Effective(all, null)!.Id);
        Assert.Equal(b.Id, PipelineRules.NextStage(all, null)!.Id);
        Assert.Equal(b.Id, PipelineRules.NextStage(all, a.Id)!.Id); // the retired stage is skipped
        Assert.Equal(c.Id, PipelineRules.NextStage(all, b.Id)!.Id);
        Assert.Null(PipelineRules.NextStage(all, c.Id));
        Assert.Equal(gone.Id, PipelineRules.Effective(all, gone.Id)!.Id); // an application that stands in a retired stage stays there
    }

    private static TemplateRule Template() => new(
        [new Competency("skills", 3, new Dictionary<string, string> { ["en"] = "Skills" }), new Competency("culture", 1, new Dictionary<string, string> { ["en"] = "Culture" })], 1, 5);

    [Fact]
    public void FR_HRM_REC_07_the_weighted_result_is_exact_decimal_and_needs_every_competency()
    {
        Assert.Equal(4.0000m, ScorecardRules.Overall(Template(), new Dictionary<string, decimal> { ["skills"] = 5, ["culture"] = 1 })); // (15 + 1) / 4
        Assert.Equal(3.25m, ScorecardRules.Overall(Template(), new Dictionary<string, decimal> { ["skills"] = 3, ["culture"] = 4 })); // (9 + 4) / 4
        Assert.Equal(1.3333m, ScorecardRules.Overall(new TemplateRule([new Competency("a", 1, new Dictionary<string, string>()), new Competency("b", 1, new Dictionary<string, string>()), new Competency("c", 1, new Dictionary<string, string>())], 1, 5),
            new Dictionary<string, decimal> { ["a"] = 1, ["b"] = 1, ["c"] = 2 })); // 4 / 3 to four places
        Assert.Null(ScorecardRules.Overall(Template(), new Dictionary<string, decimal> { ["skills"] = 5 }));
    }

    [Fact]
    public void FR_HRM_REC_07_a_rating_must_lie_on_the_scale()
    {
        var t = Template();
        Assert.True(ScorecardRules.OnScale(t, 1));
        Assert.True(ScorecardRules.OnScale(t, 4.5m));
        Assert.False(ScorecardRules.OnScale(t, 0.9m));
        Assert.False(ScorecardRules.OnScale(t, 5.1m));
        Assert.True(ScorecardRules.ValidScale(1, 5));
        Assert.False(ScorecardRules.ValidScale(5, 5));
        Assert.False(ScorecardRules.ValidScale(-1, 5));
    }

    [Fact]
    public void FR_HRM_REC_07_a_template_needs_valid_competencies()
    {
        using var ok = JsonDocument.Parse("""[{"code":"skills","weight":2,"label":{"en":"Skills","ur":"مہارت"}}]""");
        Assert.NotNull(ScorecardRules.ParseCompetencies(ok.RootElement.Clone()));
        using var noLabel = JsonDocument.Parse("""[{"code":"skills","weight":2,"label":{}}]""");
        Assert.Null(ScorecardRules.ParseCompetencies(noLabel.RootElement.Clone()));
        using var zero = JsonDocument.Parse("""[{"code":"skills","weight":0,"label":{"en":"S"}}]""");
        Assert.Null(ScorecardRules.ParseCompetencies(zero.RootElement.Clone()));
        using var twice = JsonDocument.Parse("""[{"code":"a","weight":1,"label":{"en":"A"}},{"code":"a","weight":1,"label":{"en":"B"}}]""");
        Assert.Null(ScorecardRules.ParseCompetencies(twice.RootElement.Clone()));
        using var empty = JsonDocument.Parse("[]");
        Assert.Null(ScorecardRules.ParseCompetencies(empty.RootElement.Clone()));
    }

    [Fact]
    public void FR_HRM_REC_07_the_aggregate_gives_average_spread_and_each_recommendation()
    {
        Guid a = Guid.CreateVersion7(), b = Guid.CreateVersion7();
        var aggregate = ScorecardRules.Aggregate([
            new SubmittedCard(a, 4m, "yes", new Dictionary<string, decimal> { ["skills"] = 4 }),
            new SubmittedCard(b, 2m, "no", new Dictionary<string, decimal> { ["skills"] = 2 }),
            new SubmittedCard(Guid.CreateVersion7(), 3m, "yes", new Dictionary<string, decimal> { ["skills"] = 3 })]);
        Assert.Equal(3, aggregate.Count);
        Assert.Equal(3m, aggregate.Average);
        Assert.Equal(2m, aggregate.Spread);
        Assert.Equal(3m, aggregate.ByCompetency["skills"]);
        Assert.Equal(2, aggregate.Recommendations["yes"]);
        Assert.Equal(1, aggregate.Recommendations["no"]);
        Assert.Null(ScorecardRules.Aggregate([]).Average);
    }

    [Theory]
    [InlineData(false, false, false, true)] // blind off: others' submitted cards are readable
    [InlineData(true, false, false, false)] // blind on and my own card is not submitted: refused (BR-13)
    [InlineData(true, false, true, true)] // blind on, my own card submitted
    [InlineData(true, true, false, true)] // HR and recruiters read all scores
    public void BR_13_blind_scoring_holds_back_others_until_the_reader_has_submitted(bool blind, bool readsAll, bool ownSubmitted, bool allowed) =>
        Assert.Equal(allowed, ScorecardRules.MaySeeOthers(blind, readsAll, ownSubmitted));

    [Fact]
    public void FR_HRM_REC_06_the_calendar_file_escapes_text_folds_long_lines_and_carries_the_time_in_utc()
    {
        var ics = IcsWriter.Event("interview-1@erp", new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 3, 2, 9, 30, 0, TimeSpan.FromHours(5)),
            new DateTimeOffset(2027, 3, 2, 10, 30, 0, TimeSpan.FromHours(5)), "Interview: Engineer, Lahore; round 1", "Room 4\nFloor 2", new string('x', 200), "https://meet.example.com/a");
        Assert.StartsWith("BEGIN:VCALENDAR\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTART:20270302T043000Z\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Interview: Engineer\\, Lahore\\; round 1\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("LOCATION:Room 4\\nFloor 2\r\n", ics, StringComparison.Ordinal);
        Assert.All(ics.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75, line));
        Assert.Contains("STATUS:CONFIRMED", ics, StringComparison.Ordinal);
        Assert.Contains("METHOD:CANCEL", IcsWriter.Event("u", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1), "x", null, null, null, cancelled: true), StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_REC_04_the_resume_reader_finds_contacts_headings_and_the_customers_own_identifier_pattern()
    {
        const string text = "Jane Doe\njane.doe@example.com\n+92 300 1234567\nID: 12345-1234567-1\n\nEducation\n- BSc Computer Science\n- MSc Data Science\nExperience\nAcme Ltd, engineer, 2019 to 2024\nSkills:\nSQL\nC#\n";
        var found = ResumeRules.Suggest(text, [@"test_id=\d{5}-\d{7}-\d", "broken=(", "noequals"]);
        Assert.Equal("jane.doe@example.com", found.Single(s => s.Field == "email").Values[0]);
        Assert.Equal("+92 300 1234567", found.Single(s => s.Field == "phone").Values[0]);
        var id = found.Single(s => s.Field == "nationalId");
        Assert.Equal(("12345-1234567-1", "test_id"), (id.Values[0], id.Kind));
        Assert.Equal(["BSc Computer Science", "MSc Data Science"], found.Single(s => s.Field == "education").Values);
        Assert.Equal(["Acme Ltd, engineer, 2019 to 2024"], found.Single(s => s.Field == "experience").Values);
        Assert.Equal(["SQL", "C#"], found.Single(s => s.Field == "skills").Values);
    }

    [Fact]
    public void FR_HRM_REC_04_with_no_pattern_the_reader_suggests_no_identifier()
    {
        Assert.DoesNotContain(ResumeRules.Suggest("ID 12345-1234567-1", []), s => s.Field == "nationalId");
    }

    [Fact]
    public void FR_HRM_REC_04_a_docx_gives_its_text_and_a_file_that_is_not_a_docx_gives_none()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Education</w:t></w:r></w:p><w:p><w:r><w:t>BSc</w:t></w:r><w:r><w:t> Physics</w:t></w:r></w:p></w:body></w:document>""");
        }

        var text = ResumeRules.DocxText(stream.ToArray());
        Assert.NotNull(text);
        Assert.Equal(["BSc Physics"], ResumeRules.Sections(text).Single(s => s.Field == "education").Items);
        Assert.Null(ResumeRules.DocxText(Encoding.UTF8.GetBytes("not a zip")));
    }

    [Fact]
    public void FR_HRM_REC_04_a_docx_with_a_doctype_is_refused_so_no_entity_is_ever_expanded()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write("""<?xml version="1.0"?><!DOCTYPE d [<!ENTITY x SYSTEM "file:///etc/passwd">]><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>&x;</w:t></w:r></w:p></w:body></w:document>""");
        }

        Assert.Null(ResumeRules.DocxText(stream.ToArray()));
    }
}
