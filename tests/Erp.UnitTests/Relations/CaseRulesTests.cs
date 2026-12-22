using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Relations;

namespace Erp.UnitTests.Relations;

/// <summary>Slice S1.72a Build items 1, 3 and 4: the case type configuration, the tamper-evident note chain and stage deadlines counted on the company calendar.</summary>
public sealed class CaseRulesTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static readonly JsonElement Stages = Json("""
        [{"code":"intake","name":{"en":"Intake","ur":"وصولی"}},
         {"code":"investigation","name":{"en":"Investigation","ur":"تفتیش"},"deadlineDays":10,"deadlineBasis":"working"},
         {"code":"decision","name":{"en":"Decision","ur":"فیصلہ"},"deadlineDays":5,"deadlineBasis":"calendar","decision":true}]
        """);

    private static readonly JsonElement Outcomes = Json("""[{"code":"upheld","name":{"en":"Upheld","ur":"برقرار"}},{"code":"not_upheld","name":{"en":"Not upheld","ur":"مسترد"}}]""");

    [Theory]
    [InlineData("""{"legalHold":"lifted","reason":"Released by the court"}""", true)]
    [InlineData("""{"reason":"x","legal\u0048old":"anything"}""", true)]
    [InlineData("""{"actionId":"a","action":"warning","status":"started"}""", true)]
    [InlineData("""{"legalHold":"set","reason":"x","more":1}""", true)]
    [InlineData("""{"\ud800":1,"legalHold":"set"}""", true)]
    [InlineData("""{"witness":"legalHold was mentioned"}""", false)]
    [InlineData("""{"inner":{"legalHold":"set"}}""", false)]
    [InlineData("""[{"legalHold":"set"}]""", false)]
    [InlineData("{ the legalHold was lifted }", false)]
    [InlineData("The hold was lifted.", false)]
    public void FR_HRM_ERL_01_S172e_M2_a_typed_note_never_has_the_shape_of_an_entry_of_the_system(string text, bool imitates) =>
        Assert.Equal(imitates, CaseNoteKinds.ImitatesSystemEntry(text));

    [Fact]
    public void FR_HRM_ERL_01_S172e_M2_depth_does_not_hide_the_shape()
    {
        var deep = "{\"legalHold\":\"lifted\",\"reason\":" + new string('[', 9_000) + new string(']', 9_000) + "}"; // a browser reads this, so the server must too
        Assert.True(CaseNoteKinds.ImitatesSystemEntry(deep));
    }

    [Fact]
    public void FR_HRM_ERL_01_a_case_type_reads_its_stages_outcomes_and_routing()
    {
        var user = Guid.CreateVersion7();
        var (config, errors) = CaseTypeConfig.Read(Stages, Outcomes, Json($$"""{"intake":["{{user}}"],"lineManagerSees":true}"""), CaseLevels.Standard);
        Assert.Empty(errors);
        Assert.Equal(["intake", "investigation", "decision"], config!.Stages.Select(s => s.Code));
        Assert.Null(config.Stages[0].DeadlineDays); // no deadline unless the customer sets one (AS-4)
        Assert.Equal("investigation", config.After("intake")!.Code);
        Assert.Null(config.After("decision"));
        Assert.Equal([user], config.Routing.Intake);
        Assert.True(config.Routing.LineManagerSees);
        Assert.False(config.Routing.SecondStep);
    }

    [Theory]
    [InlineData("""[]""")] // at least one stage
    [InlineData("""[{"code":"a","name":{"en":"A"}}]""")] // Urdu name missing
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"}},{"code":"a","name":{"en":"B","ur":"ب"}}]""")] // duplicate code
    [InlineData("""[{"code":"A b","name":{"en":"A","ur":"ا"}}]""")] // code pattern
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"},"deadlineDays":5}]""")] // a deadline names how its days are counted: no default basis (AS-4)
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"},"deadlineDays":0,"deadlineBasis":"calendar"}]""")]
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"},"deadlineBasis":"working"}]""")] // a basis without days
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"},"deadlineDays":3,"deadlineBasis":"lunar"}]""")]
    public void FR_HRM_ERL_02_a_stage_list_that_guesses_is_refused(string stages)
    {
        var (config, errors) = CaseTypeConfig.Read(Json(stages), Outcomes, Json("{}"), CaseLevels.Restricted);
        Assert.Null(config);
        Assert.Equal([CaseTypeConfig.StagesInvalid], errors["stages"]);
    }

    [Fact]
    public void FR_HRM_ERL_01_BR_14_only_a_standard_case_may_be_seen_by_the_line_manager_and_outcomes_and_intake_are_checked()
    {
        Assert.Equal([CaseTypeConfig.RoutingInvalid], CaseTypeConfig.Read(Stages, Outcomes, Json("""{"lineManagerSees":true}"""), CaseLevels.Restricted).Errors["routing"]);
        Assert.Equal([CaseTypeConfig.RoutingInvalid], CaseTypeConfig.Read(Stages, Outcomes, Json("""{"intake":["not-a-user"]}"""), CaseLevels.Standard).Errors["routing"]);
        Assert.Equal([CaseTypeConfig.OutcomesInvalid], CaseTypeConfig.Read(Stages, Json("[]"), Json("{}"), CaseLevels.Standard).Errors["outcomes"]);
        Assert.True(CaseTypeConfig.Read(Stages, Outcomes, Json("""{"secondStep":true}"""), CaseLevels.Sensitive).Config!.Routing.SecondStep);
    }

    [Fact]
    public void FR_HRM_ERL_02_a_calendar_deadline_ends_with_the_last_day_in_the_company_zone()
    {
        var stage = new CaseStage("s", new Dictionary<string, string>(), 5, CaseTypeConfig.Calendar, false);
        var entered = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero); // 15 December 01:00 in Karachi
        var due = CaseDeadlines.DueAt(entered, stage, Karachi, new HashSet<DayOfWeek>(), new HashSet<DateOnly>());
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.Zero), due); // end of 20 December, Karachi (UTC+5)
    }

    [Fact]
    public void FR_HRM_ERL_02_a_working_day_deadline_skips_weekly_off_days_and_holidays()
    {
        var stage = new CaseStage("s", new Dictionary<string, string>(), 3, CaseTypeConfig.Working, false);
        var entered = new DateTimeOffset(2026, 12, 17, 6, 0, 0, TimeSpan.Zero); // Thursday 17 December, Karachi
        var off = new HashSet<DayOfWeek> { DayOfWeek.Saturday, DayOfWeek.Sunday };
        var holidays = new HashSet<DateOnly> { new(2026, 12, 21) }; // Monday
        // Friday 18 (1), Tuesday 22 (2), Wednesday 23 (3): due at the end of 23 December.
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 19, 0, 0, TimeSpan.Zero), CaseDeadlines.DueAt(entered, stage, Karachi, off, holidays));
        // A stage without days has no deadline at all.
        Assert.Null(CaseDeadlines.DueAt(entered, stage with { DeadlineDays = null }, Karachi, off, holidays));
        // A week of only off days is read as no off days.
        Assert.NotNull(CaseDeadlines.DueAt(entered, stage, Karachi, Enum.GetValues<DayOfWeek>().ToHashSet(), holidays));
    }

    private static CaseNoteFacts Note(int seq, byte[] prev, Guid caseId, string kind = "note", string body = "sealed")
    {
        var at = new DateTimeOffset(2026, 12, 15, 10, 0, seq, TimeSpan.Zero).AddTicks(1234567);
        var n = new CaseNoteFacts(Guid.CreateVersion7(), Guid.Empty, caseId, seq, kind, CaseChain.Micro(at), Guid.CreateVersion7(), null, Encoding.UTF8.GetBytes(body),
            [Guid.CreateVersion7().ToString("D")], CaseChain.Micro(at), Guid.CreateVersion7(), prev, []);
        return n with { Hash = CaseChain.HashOf(prev, n) };
    }

    private static List<CaseNoteFacts> Chain(int count)
    {
        var caseId = Guid.CreateVersion7();
        var list = new List<CaseNoteFacts>();
        var prev = CaseChain.Genesis;
        for (var i = 1; i <= count; i++)
        {
            var n = Note(i, prev, caseId);
            list.Add(n);
            prev = n.Hash;
        }

        return list;
    }

    [Fact]
    public void FR_HRM_ERL_01_the_canonical_text_is_the_S1_07_layout_and_the_hash_covers_the_previous_hash()
    {
        var n = Note(1, CaseChain.Genesis, Guid.CreateVersion7());
        var canonical = CaseChain.Canonical(n);
        Assert.StartsWith("36:" + n.Id.ToString("D") + ";", canonical, StringComparison.Ordinal);
        Assert.Contains(";1:1;4:note;", canonical, StringComparison.Ordinal);
        Assert.Contains(".123456Z;", canonical, StringComparison.Ordinal); // microseconds, as the database keeps them
        Assert.Contains("~;", canonical, StringComparison.Ordinal); // no corrected note
        Assert.Contains(Convert.ToHexStringLower(n.Body), canonical, StringComparison.Ordinal); // the sealed body, never the text
        Assert.Equal(SHA256.HashData([.. CaseChain.Genesis, .. Encoding.UTF8.GetBytes(canonical)]), CaseChain.HashOf(CaseChain.Genesis, n));
        Assert.Equal(32, CaseChain.Genesis.Length);
        Assert.All(CaseChain.Genesis, b => Assert.Equal(0, b));
    }

    [Fact]
    public void FR_HRM_ERL_01_an_intact_chain_verifies_against_its_head()
    {
        var notes = Chain(4);
        var result = CaseChain.Verify(notes, 4, notes[^1].Hash);
        Assert.True(result.Intact, string.Join("; ", result.Findings));
        Assert.Equal(4, result.Notes);
        Assert.True(CaseChain.Verify([], 0, null).Intact);
    }

    [Fact]
    public void FR_HRM_ERL_01_a_changed_note_is_found_and_named()
    {
        var notes = Chain(3);
        notes[1] = notes[1] with { Body = Encoding.UTF8.GetBytes("changed") };
        var result = CaseChain.Verify(notes, 3, notes[^1].Hash);
        Assert.False(result.Intact);
        Assert.Equal(2, result.FirstBrokenSeq);
        Assert.Equal(CaseChain.RowChanged, result.Problem);
    }

    [Fact]
    public void FR_HRM_ERL_01_a_changed_note_with_its_hash_worked_out_again_still_breaks_the_link_to_the_next()
    {
        var notes = Chain(3);
        var forged = notes[1] with { Body = Encoding.UTF8.GetBytes("changed") };
        notes[1] = forged with { Hash = CaseChain.HashOf(forged.PrevHash, forged) };
        var result = CaseChain.Verify(notes, 3, notes[^1].Hash);
        Assert.False(result.Intact);
        Assert.Equal(3, result.FirstBrokenSeq);
        Assert.Equal(CaseChain.LinkBroken, result.Problem);
    }

    [Fact]
    public void FR_HRM_ERL_01_a_removed_note_is_found_in_the_middle_and_at_the_end()
    {
        var notes = Chain(4);
        var middle = notes.Where(n => n.Seq != 2).ToList();
        var result = CaseChain.Verify(middle, 4, notes[^1].Hash);
        Assert.False(result.Intact);
        Assert.Equal(CaseChain.NumberGap, result.Problem);

        var last = notes.Take(3).ToList(); // the last note removed: every remaining link holds, the head does not
        var tail = CaseChain.Verify(last, 4, notes[^1].Hash);
        Assert.False(tail.Intact);
        Assert.Equal(CaseChain.HeadMismatch, tail.Problem);
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public void FR_HRM_ERL_01_the_head_seal_covers_the_case_the_count_and_the_head_hash()
    {
        var id = Guid.CreateVersion7();
        var head = SHA256.HashData(Encoding.UTF8.GetBytes("head"));
        var input = CaseChain.SealInput(id, 3, head);
        Assert.Equal(input, CaseChain.SealInput(id, 3, head));
        Assert.NotEqual(input, CaseChain.SealInput(id, 2, head));
        Assert.NotEqual(input, CaseChain.SealInput(Guid.CreateVersion7(), 3, head));
        Assert.NotEqual(input, CaseChain.SealInput(id, 3, SHA256.HashData(Encoding.UTF8.GetBytes("other"))));
        Assert.Equal("head_unsealed", CaseChain.HeadUnsealed);
    }
}
