using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Application.Relations;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.UnitTests.Relations;

/// <summary>
/// Slice S1.72b (CR-166; FR-HRM-ERL-02, -03, BR-14, GHR-05): the type's appeal stage, committee, outcome actions and templates, the checks of harassment and anonymous
/// types, the anonymous reporter's code, the retention rule, the watermarked export, the chain of a purged case and the privacy gate of an open case.
/// </summary>
public sealed class CaseDisciplineRulesTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static readonly JsonElement Outcomes = Json("""[{"code":"warning","name":{"en":"Warning","ur":"تنبیہ"},"action":"warning"},{"code":"cleared","name":{"en":"Cleared","ur":"بری"}}]""");

    private static JsonElement Stages(string appeal = ""","appeal":true""") => Json("""
        [{"code":"allegation","name":{"en":"Allegation","ur":"الزام"}},
         {"code":"show_cause","name":{"en":"Show cause","ur":"وجہ بتاؤ"}},
         {"code":"decision","name":{"en":"Decision","ur":"فیصلہ"},"decision":true},
         {"code":"appeal","name":{"en":"Appeal","ur":"اپیل"}
        """ + appeal + "}]");

    [Fact]
    public void FR_HRM_ERL_02_a_disciplinary_type_reads_its_appeal_stage_committee_and_the_action_an_outcome_proposes()
    {
        var member = Guid.CreateVersion7();
        var (config, errors) = CaseTypeConfig.Read(Stages(), Outcomes, Json($$"""{"committee":["{{member}}"]}"""), CaseLevels.Sensitive);
        Assert.Empty(errors);
        Assert.Equal("appeal", config!.AppealStage!.Code);
        Assert.Equal([member], config.Routing.CommitteeUsers);
        Assert.Equal(CaseActions.Warning, config.Outcomes[0].Action);
        Assert.Null(config.Outcomes[1].Action); // an outcome proposes nothing unless the type says so
    }

    [Theory]
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"},"appeal":true}]""")] // never the first stage
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"}},{"code":"b","name":{"en":"B","ur":"ب"},"appeal":true},{"code":"c","name":{"en":"C","ur":"ج"},"appeal":true}]""")] // one appeal stage
    [InlineData("""[{"code":"a","name":{"en":"A","ur":"ا"}},{"code":"b","name":{"en":"B","ur":"ب"},"appeal":"yes"}]""")]
    public void FR_HRM_ERL_02_an_appeal_stage_that_is_first_doubled_or_not_a_flag_is_refused(string stages)
    {
        var (config, errors) = CaseTypeConfig.Read(Json(stages), Outcomes, Json("{}"), CaseLevels.Restricted);
        Assert.Null(config);
        Assert.Equal([CaseTypeConfig.StagesInvalid], errors["stages"]);
    }

    [Fact]
    public void FR_HRM_ERL_02_finding_6_an_outcome_proposes_only_a_known_action_and_a_committee_lists_distinct_users()
    {
        var (_, badAction) = CaseTypeConfig.Read(Stages(), Json("""[{"code":"x","name":{"en":"X","ur":"ا"},"action":"dismiss_now"}]"""), Json("{}"), CaseLevels.Restricted);
        Assert.Equal([CaseTypeConfig.OutcomesInvalid], badAction["outcomes"]);
        var twice = Guid.CreateVersion7();
        var (_, badCommittee) = CaseTypeConfig.Read(Stages(), Outcomes, Json($$"""{"committee":["{{twice}}","{{twice}}"]}"""), CaseLevels.Sensitive);
        Assert.Equal([CaseTypeConfig.RoutingInvalid], badCommittee["routing"]);
    }

    [Fact]
    public void FR_HRM_ERL_02_templates_are_named_by_stage_and_a_stage_the_type_lacks_or_a_bad_code_is_refused()
    {
        var (config, _) = CaseTypeConfig.Read(Stages(), Outcomes, Json("{}"), CaseLevels.Restricted);
        var templates = CaseTemplates.Read(Json("""{"show_cause":["case_show_cause","case_hearing_notice"],"decision":["case_outcome_letter"]}"""), config!.Stages)!;
        Assert.True(CaseTemplates.Names(templates, "case_outcome_letter"));
        Assert.False(CaseTemplates.Names(templates, "letter_warning"));
        Assert.Empty(CaseTemplates.Read(default, config.Stages)!);
        Assert.Null(CaseTemplates.Read(Json("""{"hearing":["case_hearing_notice"]}"""), config.Stages)); // no such stage
        Assert.Null(CaseTemplates.Read(Json("""{"decision":["Case Letter"]}"""), config.Stages));
        Assert.Null(CaseTemplates.Read(Json("""{"decision":"case_outcome_letter"}"""), config.Stages));
    }

    [Fact]
    public void FR_HRM_ERL_03_a_harassment_type_is_sensitive_and_only_some_kinds_take_anonymous_reports()
    {
        Assert.Equal(CaseTypeChecks.HarassmentSensitive, CaseTypeChecks.Level("harassment", CaseLevels.Restricted));
        Assert.Null(CaseTypeChecks.Level("harassment", CaseLevels.Sensitive));
        Assert.Null(CaseTypeChecks.Level("grievance", CaseLevels.Standard));
        Assert.Equal(CaseTypeChecks.AnonymousKind, CaseTypeChecks.Anonymous("grievance", true)); // one's own matter is raised signed in
        Assert.Equal(CaseTypeChecks.AnonymousKind, CaseTypeChecks.Anonymous("disciplinary", true));
        Assert.Null(CaseTypeChecks.Anonymous("harassment", true));
        Assert.Null(CaseTypeChecks.Anonymous("disciplinary", false));
        Assert.Contains("harassment", CaseKinds.RaisedByEmployees);
    }

    [Fact]
    public void FR_HRM_ERL_03_finding_5_a_reporter_code_carries_128_random_bits_and_reads_back_forgivingly()
    {
        var (display, normal) = AnonymousCodes.New();
        Assert.Equal(AnonymousCodes.Length, normal.Length);
        Assert.Equal(normal, AnonymousCodes.Normalize(display));
        Assert.Equal(normal, AnonymousCodes.Normalize(display.ToLowerInvariant().Replace('-', ' ')));
        Assert.NotEqual(normal, AnonymousCodes.New().Normal);
        Assert.Null(AnonymousCodes.Normalize(normal[..^1])); // too short
        Assert.Null(AnonymousCodes.Normalize(normal[..^1] + "U")); // U is not in the alphabet
        Assert.Null(AnonymousCodes.Normalize(null));
        Assert.Equal(AnonymousCodes.Normalize("0" + normal[1..]), AnonymousCodes.Normalize("O" + normal[1..])); // O read as zero

        // Every 5 bits of the 16 bytes are written: two different byte strings never give the same code.
        Assert.Equal("00000000000000000000000000", AnonymousCodes.Encode(new byte[16]));
        Assert.Equal("ZZZZZZZZZZZZZZZZZZZZZZZZZW", AnonymousCodes.Encode(Enumerable.Repeat((byte)0xFF, 16).ToArray()));
    }

    [Theory]
    [InlineData(CaseStatuses.Open, true, "received")]
    [InlineData(CaseStatuses.Open, false, "in_progress")]
    [InlineData(CaseStatuses.DecisionPending, false, "in_progress")]
    [InlineData(CaseStatuses.Decided, false, "closed")]
    [InlineData(CaseStatuses.Withdrawn, true, "closed")]
    public void FR_HRM_ERL_03_a_reporter_sees_a_neutral_status_never_an_outcome(string status, bool first, string expected) =>
        Assert.Equal(expected, AnonymousCodes.Status(status, first));

    [Fact]
    public void GHR_05_AS_4_a_closed_case_is_purged_only_after_the_customers_period_never_open_held_or_without_a_period()
    {
        var closed = new DateTimeOffset(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);
        Assert.True(CaseRetentionRules.PurgeDue(CaseStatuses.Closed, closed, false, false, 6, closed.AddMonths(6)));
        Assert.False(CaseRetentionRules.PurgeDue(CaseStatuses.Closed, closed, false, false, 6, closed.AddMonths(6).AddMinutes(-1)));
        Assert.True(CaseRetentionRules.PurgeDue(CaseStatuses.Withdrawn, closed, false, false, 6, closed.AddYears(1)));
        Assert.False(CaseRetentionRules.PurgeDue(CaseStatuses.Closed, closed, false, false, 0, closed.AddYears(50))); // no period set: never
        Assert.False(CaseRetentionRules.PurgeDue(CaseStatuses.Closed, closed, true, false, 6, closed.AddYears(1))); // legal hold
        Assert.False(CaseRetentionRules.PurgeDue(CaseStatuses.Decided, closed, false, false, 6, closed.AddYears(1))); // not closed
        Assert.False(CaseRetentionRules.PurgeDue(CaseStatuses.Closed, closed, false, true, 6, closed.AddYears(1))); // already purged
    }

    [Fact]
    public void BR_14_an_export_starts_with_its_watermark_and_never_lets_a_spreadsheet_run_a_value()
    {
        var csv = Encoding.UTF8.GetString(CaseExportCsv.Build(["CONFIDENTIAL case record CASE-1", "Reason: hearing bundle, tribunal"],
            [["1", "note", "2027-01-01T00:00:00Z", "A, B", "=HYPERLINK(\"x\")", null, "ab"], ["2", "note", "2027-01-02T00:00:00Z", "C", "+1 and \"quoted\"", "f1;f2", "cd"]]));
        var lines = csv.TrimStart('﻿').Split("\r\n");
        Assert.Equal("# CONFIDENTIAL case record CASE-1", lines[0]);
        Assert.Equal("# \"Reason: hearing bundle, tribunal\"", lines[1]);
        Assert.Equal(string.Join(',', CaseExportCsv.Header), lines[2]);
        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", lines[3], StringComparison.Ordinal);
        Assert.Contains("\"A, B\"", lines[3], StringComparison.Ordinal);
        Assert.Contains("\"'+1 and \"\"quoted\"\"\"", lines[4], StringComparison.Ordinal);
        Assert.Equal("'-5", CaseExportCsv.Cell("-5"));
        Assert.Equal("'@sum", CaseExportCsv.Cell("@sum"));
    }

    [Fact]
    public void FR_HRM_ERL_01_item_12_a_purged_note_keeps_its_place_in_the_chain_and_a_removed_one_is_still_found()
    {
        var caseId = Guid.CreateVersion7();
        var at = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
        var notes = new List<CaseNoteFacts>();
        var prev = CaseChain.Genesis;
        for (var seq = 1; seq <= 3; seq++)
        {
            var n = new CaseNoteFacts(Guid.CreateVersion7(), Guid.Empty, caseId, seq, CaseNoteKinds.Note, CaseChain.Micro(at.AddMinutes(seq)), Guid.CreateVersion7(), null,
                Encoding.UTF8.GetBytes("sealed " + seq), [], CaseChain.Micro(at.AddMinutes(seq)), Guid.CreateVersion7(), prev, []);
            n = n with { Hash = CaseChain.HashOf(prev, n) };
            notes.Add(n);
            prev = n.Hash;
        }

        // The purge empties every body: the content no longer matches the hashes, the order still does.
        var purged = notes.Select(n => n with { Body = [], Purged = true }).ToList();
        Assert.True(CaseChain.Verify(purged, 3, purged[^1].Hash).Intact);
        Assert.False(CaseChain.Verify(notes.Select(n => n with { Body = [] }).ToList(), 3, notes[^1].Hash).Intact); // an emptied body that is not a purge is a change
        var removed = CaseChain.Verify([purged[0], purged[2]], 3, purged[^1].Hash);
        Assert.False(removed.Intact);
        Assert.Equal(CaseChain.NumberGap, removed.Problem);
    }

    [Fact]
    public void GHR_05_R_1296_a_party_to_an_open_case_keeps_their_identity_whatever_the_periods()
    {
        var today = new DateOnly(2030, 6, 15);
        var identity = new PersonalDataCategory(PrivacyRules.Identity, PersonalDataActions.Anonymise, ["hrm.persons"], PrivacyRules.Identity);
        var cases = new PersonalDataCategory("cases", PersonalDataActions.Keep, ["hrm.cases"], "cases", "privacy.keep.cases", AttributesIdentity: true, Confidential: true);
        var periods = new Dictionary<string, PrivacyRules.Period>(StringComparer.Ordinal) { ["identity"] = new(12, "tenant"), ["cases"] = new(12, "tenant") };
        var facts = new PrivacyRules.Facts(false, today.AddYears(-5), false, today);

        var open = PrivacyRules.Plan([new(identity, 1, null), new(cases, 2, "privacy.refused.case_open")], [], periods, facts).ToDictionary(i => i.Category);
        Assert.Equal(PrivacyRules.Refused, open["identity"].Outcome);
        // S1.93 (R-2844): the refusal names neither the case nor a day; the same is said while the period of cases is unknown or running.
        foreach (var plan in new[]
                 {
                     open,
                     PrivacyRules.Plan([new(identity, 1, null), new(cases, 2, null)], [], new Dictionary<string, PrivacyRules.Period>(periods) { ["cases"] = new(120, "tenant") }, facts).ToDictionary(i => i.Category),
                 })
        {
            Assert.Equal((PrivacyRules.KeptRecordsRunning, null, null), (plan["identity"].Reason, plan["identity"].Until, plan["identity"].RetainUntil));
        }

        // Whether somebody has cases at all is not told: the same line for two and for none; and any other reason is told first.
        var none = PrivacyRules.Plan([new(identity, 1, null), new(cases, 0, null)], [], periods, facts).ToDictionary(i => i.Category);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(none["cases"]), System.Text.Json.JsonSerializer.Serialize(open["cases"]));
        Assert.Null(open["cases"].Records);
        Assert.Equal(PrivacyRules.LegalHold, PrivacyRules.Plan([new(identity, 1, null), new(cases, 2, "privacy.refused.case_open")], [], periods, facts with { LegalHold = true }).Single(i => i.Category == "identity").Reason);

        var closed = PrivacyRules.Plan([new(identity, 1, null), new(cases, 2, null)], [], periods, facts).ToDictionary(i => i.Category);
        Assert.Equal(PrivacyRules.Allowed, closed["identity"].Outcome); // closed and past every period: the identity may go
    }
}
