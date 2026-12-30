#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// Employee relations part b through the real API, workflow engine, template service (Chromium), job runner and PostgreSQL (slice S1.72b Build items 8, 9, 12, 13;
/// FR-HRM-ERL-02, -03, BR-14, GHR-05, FR-XM-05, FR-XM-32; review S1.72 L5, L6): disciplinary notices, replies and hearings in the chain with their documents in English
/// and Urdu, one appeal decided by someone else, the actions an outcome only proposes, the conflict-of-interest block and restricted notices of sensitive cases, the line
/// manager's list, held changes of case types, exports held for a second reader, legal hold, the retention purge and the privacy of a party.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CaseDisciplineTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "csb");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task SettingAsync(string key, string json)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await Recruitment.CareersSupport.SetAsync(c, key, json, Ct);
    }

    private async Task<Guid> NoteOfKindAsync(Guid caseId, string kind) =>
        await _h.ScalarAsync<Guid>("select id from hrm.case_notes where case_id = $1 and kind = $2 order by seq desc limit 1", Ct, caseId, kind);

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_02_notices_replies_and_hearings_go_into_the_chain_and_the_notice_is_printed_from_the_template_in_english_and_urdu()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.DisciplinaryTypeAsync());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { }, Ct)).Status); // allegation -> show cause (TEST deadline)
        await r.MemberAsync(id, r.Investigator, "investigator");

        // Only an owner issues a notice; a writing member records replies and hearings.
        var byInvestigator = await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/records", new { kind = "notice", to = "respondent", text = "Explain the missing stock." }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, byInvestigator.Status);
        var notice = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/records", new
        {
            kind = "notice", to = "respondent", text = "You are asked to explain the stock missing from the store room on 3 March.", template = "case_show_cause", language = "en",
        }, Ct);
        Assert.True(notice.Status == HttpStatusCode.Created, notice.Body);
        Assert.True(notice.Json.GetProperty("documentError").ValueKind == JsonValueKind.Null, notice.Body);
        var file = notice.Json.GetProperty("document").GetProperty("fileId").GetGuid();
        var noteId = notice.Json.GetProperty("note").GetProperty("id").GetGuid();

        // The PDF names the respondent and the reply date (the stage's TEST deadline); it is a sensitive file on the case's legal hold.
        var employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Respondent);
        var english = await PdfTextAsync(r.Intake, file);
        Assert.Contains("Show-cause notice", english, StringComparison.Ordinal);
        Assert.Contains(employeeNo, english, StringComparison.Ordinal);
        Assert.Contains("reply by", english, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold and is_sensitive from doc.files where id = $1", Ct, file));
        Assert.Equal("hrm.case_notes", await _h.ScalarAsync<string>("select owner_type from doc.files where id = $1", Ct, file));

        // The same notice in Urdu, made again from the note (the S1.24b template facility, the Urdu template version).
        var urdu = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes/{noteId}/documents", new { template = "case_show_cause", language = "ur" }, Ct);
        Assert.True(urdu.Status == HttpStatusCode.Created, urdu.Body);
        var urduText = await PdfTextAsync(r.Intake, urdu.Json.GetProperty("fileId").GetGuid());
        Assert.Matches("[\u0600-\u06FF]", urduText); // the Urdu template version (a case document keeps no row in the kernel's document list, review M2)
        Assert.Contains(employeeNo, urduText, StringComparison.Ordinal);

        // Printing names a party: the template service writes the access log (print) before the file leaves the server, under the restricted case note (review M2).
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.case_notes' and entity_id = $1 and action = 'print' and actor_user_id = $2", noteId, r.Intake) >= 2);

        // Not an owner, not a template the type names, a reply with a template: refused. A non-member gets "not found", for the case and for the file.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/notes/{noteId}/documents", new { template = "case_show_cause" }, Ct)).Status);
        Assert.Contains("errors.hrm.case.template_invalid", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes/{noteId}/documents", new { template = "letter_warning" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.case.template_invalid", (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/records", new { kind = "reply", from = "respondent", text = "x", template = "case_show_cause" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.HrAdmin, $"{CaseRig.Cases}/{id}/notes/{noteId}/documents", new { template = "case_show_cause" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.HrAdmin, $"/api/doc/attachments/{file}/content", Ct)).Status);

        var reply = await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/records", new { kind = "reply", from = "respondent", text = "The stock was moved to the second store on instruction." }, Ct);
        Assert.True(reply.Status == HttpStatusCode.Created, reply.Body);
        Assert.Equal("reply", reply.Json.GetProperty("note").GetProperty("kind").GetString()); // one answer shape, with or without a document
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("document").ValueKind);
        var hearing = await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/records", new { kind = "hearing", text = "Both sides heard; the store keeper confirmed the move.", heldAt = _h.Clock.UtcNow, place = "Meeting room 2" }, Ct);
        Assert.True(hearing.Status == HttpStatusCode.Created, hearing.Body);
        Assert.Contains("errors.hrm.case.hearing_invalid", (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/records", new { kind = "hearing", text = "no date" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.case.record_party_invalid", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/records", new { kind = "notice", text = "to whom?" }, Ct)).Body, StringComparison.Ordinal);

        // Every step is a sealed note of the chain, which still verifies.
        var notes = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes", Ct);
        Assert.Equal(["notice", "reply", "hearing"], notes.Json.GetProperty("items").EnumerateArray().Select(n => n.GetProperty("kind").GetString()).ToArray());
        Assert.Contains("second store", notes.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and position(convert_to('second store', 'UTF8') in body) > 0", id)); // sealed at rest
        Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct)).Json.GetProperty("intact").GetBoolean());
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "FR-XM-32")]
    [Trait("Requirement", "FR-XM-05")]
    [Fact]
    public async Task FR_HRM_ERL_02_finding_6_an_outcome_only_proposes_an_action_and_one_appeal_is_decided_by_someone_who_did_not_decide_before()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.DisciplinaryTypeAsync());
        await r.MemberAsync(id, r.Decider, "decider");
        await r.MemberAsync(id, r.SecondDecider, "decider");
        var events = await CountAsync("select count(*) from hrm.employment_events where employment_id = $1", r.Respondent);
        await r.DecideAsync(id, "dismissal", r.Decider);

        // The decided outcome proposes a termination to the owners; nothing reaches the employment (finding 6).
        var actions = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions", Ct);
        var first = actions.Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("termination", first.GetProperty("action").GetString());
        Assert.Equal("proposed", first.GetProperty("status").GetString());
        Assert.Equal(r.Respondent, first.GetProperty("employmentId").GetGuid());
        Assert.Equal(events, await CountAsync("select count(*) from hrm.employment_events where employment_id = $1", r.Respondent));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, r.Respondent));

        // The appeal: only an owner records it; the case reopens in the appeal stage and the first proposal waits no more.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Decider, $"{CaseRig.Cases}/{id}/appeal", new { text = "Disproportionate." }, Ct)).Status);
        var appeal = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/appeal", new { text = "The penalty is disproportionate to a first offence." }, Ct);
        Assert.True(appeal.Status == HttpStatusCode.OK, appeal.Body);
        Assert.Equal("open", appeal.Text("status"));
        Assert.Equal("appeal", appeal.Text("stage"));
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.case_actions where id = $1", Ct, first.GetProperty("id").GetGuid()));

        // The appeal has deciders of its own: the first decider cannot decide it; the second decider does.
        var again = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "warning", reasons = "First offence.", deciderUserId = r.Decider }, Ct);
        Assert.Contains("errors.hrm.case.appeal_decider_invalid", again.Body, StringComparison.Ordinal);
        await r.DecideAsync(id, "warning", r.SecondDecider);
        Assert.Equal("warning", await _h.ScalarAsync<string>("select outcome from hrm.cases where id = $1", Ct, id));
        Assert.Contains("errors.hrm.case.already_appealed", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/appeal", new { text = "Again." }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.case_stage_log where case_id = $1 and to_stage = 'appeal'", id));

        // The warning the appeal decided is proposed; the owner says where it was started. A record of another flow, or of somebody else, is refused.
        var warning = (await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions", Ct)).Json.GetProperty("items").EnumerateArray().Single(a => a.GetProperty("status").GetString() == "proposed");
        Assert.Equal("warning", warning.GetProperty("action").GetString());
        var actionId = warning.GetProperty("id").GetGuid();
        var foreign = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions/{actionId}/resolve", new { status = "started", kind = "letter", @ref = Guid.CreateVersion7() }, Ct);
        Assert.Contains("errors.hrm.case.action_ref_invalid", foreign.Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.case.reason_required", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions/{actionId}/resolve", new { status = "dismissed" }, Ct)).Body, StringComparison.Ordinal);
        var started = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions/{actionId}/resolve", new { status = "started", kind = "other", note = "Warning handed over in person by HR." }, Ct);
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        Assert.Contains("errors.hrm.case.action_resolved", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/actions/{actionId}/resolve", new { status = "dismissed", note = "x" }, Ct)).Body, StringComparison.Ordinal);
        var resolvedNote = await _h.ScalarAsync<Guid>("select corrects_note_id from hrm.case_notes where case_id = $1 and kind = 'addendum' order by seq desc limit 1", Ct, id);
        Assert.Equal(await _h.ScalarAsync<Guid>("select decision_note_id from hrm.case_actions where id = $1", Ct, actionId), resolvedNote); // an addendum to the decision (FR-XM-05)

        // The database keeps a resolved action as it is; the employment is still untouched.
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_actions set status = 'dismissed' where id = $1", Ct, actionId));
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.case_actions where id = $1", Ct, actionId));
        Assert.Equal(events, await CountAsync("select count(*) from hrm.employment_events where employment_id = $1", r.Respondent));

        // The decision letter is made from the appeal's decision note.
        var letter = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes/{await NoteOfKindAsync(id, "decision")}/documents", new { template = "case_outcome_letter", language = "en" }, Ct);
        Assert.True(letter.Status == HttpStatusCode.Created, letter.Body);
        Assert.Contains("Written warning", await PdfTextAsync(r.Intake, letter.Json.GetProperty("fileId").GetGuid()), StringComparison.Ordinal);
        Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct)).Json.GetProperty("intact").GetBoolean());
    }

    [Trait("Requirement", "FR-HRM-ERL-03")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_03_a_sensitive_case_invites_its_committee_refuses_a_partys_manager_and_a_declared_conflict_and_sends_restricted_notices()
    {
        var r = await CaseRig.CreateAsync(_h);

        // Harassment is always sensitive; an employee may raise one about their own matter where the type allows it.
        var restricted = await _h.PostAsync(r.Intake, "/api/hrm/case-types", new
        {
            companyId = r.Org.Company, code = "h" + Guid.NewGuid().ToString("N")[..8], name = new { en = "H", ur = "ہ" }, kind = "harassment", confidentiality = "restricted",
            stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" } } }, routing = new { },
        }, Ct);
        Assert.Contains("errors.hrm.case_type.harassment_sensitive", restricted.Body, StringComparison.Ordinal);
        var type = await r.DisciplinaryTypeAsync("sensitive", "harassment", intake: [r.Intake], committee: [r.Investigator, r.ManagerUser], employeeMayRaise: true);

        // The committee is invited, except the parties' own manager (both parties report to the rig's line manager).
        var id = await r.OpenAsync(type);
        var invited = await _h.ScalarAsync<string>("select string_agg(role, ',' order by role) from hrm.case_members where case_id = $1 and user_id = $2", Ct, id, r.Investigator);
        Assert.Equal("committee", invited);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_members where case_id = $1 and user_id = $2", id, r.ManagerUser));
        Assert.Contains("errors.hrm.case.manager_of_party", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members", new { userId = r.ManagerUser, role = "investigator" }, Ct)).Body, StringComparison.Ordinal);

        // A committee member who declares a conflict leaves and cannot be invited again.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = false, reason = "I know the respondent's family." }, Ct)).Status);
        Assert.Contains("errors.hrm.case.declared_conflict", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members", new { userId = r.Investigator, role = "committee" }, Ct)).Body, StringComparison.Ordinal);

        // Notices of a sensitive case are their own events and carry no case number.
        Assert.True(await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type = 'hrm.case.attention_sensitive'", id) >= 1);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type = 'hrm.case.attention'", id));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type like 'hrm.case.%_sensitive' and payload ? 'case_no'", id));

        // The decision request of a sensitive case is titled by a neutral reference, never its number (the administrators' monitor shows titles, R-1209).
        await r.MemberAsync(id, r.Decider, "decider");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "cleared", reasons = "Not proven.", deciderUserId = r.Decider }, Ct)).Status);
        var reference = await _h.ScalarAsync<string>("select i.context->'values'->>'case_no' from wf.workflow_instances i join hrm.cases c on c.workflow_instance_id = i.id where c.id = $1", Ct, id);
        Assert.StartsWith("#", reference, StringComparison.Ordinal);
        Assert.DoesNotContain("CASE-", reference, StringComparison.Ordinal);

        // An employee raises a harassment complaint about their own matter; the intake takes it in.
        var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, respondentEmploymentId = r.Respondent, summary = "Repeated remarks about my appearance." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_01_review_L5_a_complainants_line_manager_lists_the_standard_cases_they_may_see_and_nobody_else_does()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync(confidentiality: "standard", lineManagerSees: true));
        var hidden = await r.OpenAsync(await r.TypeAsync(confidentiality: "standard", lineManagerSees: false));
        var mine = await _h.GetAsync(r.ManagerUser, CaseRig.Cases + "?asLineManager=true", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Contains(id.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(hidden.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(r.Investigator, CaseRig.Cases + "?asLineManager=true", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(r.HrAdmin, CaseRig.Cases + "?asLineManager=true", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_ERL_01_review_L6_while_switched_on_a_case_type_change_waits_for_a_second_manager_of_case_types()
    {
        var r = await CaseRig.CreateAsync(_h);
        await SettingAsync("hrm.erl.case_types_need_approval", "true");
        try
        {
            var code = "held" + Guid.NewGuid().ToString("N")[..8];
            var held = await _h.PostAsync(r.Intake, "/api/hrm/case-types", new
            {
                companyId = r.Org.Company, code, name = new { en = "Held", ur = "روکا" }, kind = "grievance", confidentiality = "restricted",
                stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" } } },
                routing = new { intake = new[] { r.Investigator } }, reason = "New grievance intake",
            }, Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            var request = held.Json.GetProperty("requestId").GetGuid();
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_types where code = $1", code));

            // The maker never approves their own change (FR-XM-32); another holder of the permission does, and the type is made with the maker as its author.
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
            var checker = await _h.UserAsync(Ct);
            await _h.AssignAsync(checker, await _h.RoleAsync(Ct, ["hrm.case_types.manage"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
            var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Checked the intake list" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
            Assert.Equal(r.Intake, await _h.ScalarAsync<Guid>("select created_by from hrm.case_types where code = $1 and status = 'active'", Ct, code));
        }
        finally
        {
            await SettingAsync("hrm.erl.case_types_need_approval", "false");
        }
    }

    [Trait("Requirement", "BR-14")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task BR_14_a_case_export_waits_for_a_second_reader_carries_its_watermark_and_is_read_only_by_the_person_who_asked()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync(), "Allegation of falsified overtime claims in March.");
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Payroll extracts reviewed.")).Status);
        Assert.Contains("errors.hrm.case.reason_required", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/exports", new { }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.HrAdmin, $"{CaseRig.Cases}/{id}/exports", new { reason = "curious" }, Ct)).Status);
        var asked = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/exports", new { reason = "Bundle for the tribunal hearing of 12 May" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var export = asked.Json.GetProperty("id").GetGuid();

        // Never the person who asked; a designated auditor names a purpose first.
        Assert.Contains("errors.hrm.case.export_own_request", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/exports/{export}/decide", new { approve = true }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.case.purpose_required", (await _h.PostAsync(r.Auditor, $"{CaseRig.Cases}/{id}/exports/{export}/decide", new { approve = true }, Ct)).Body, StringComparison.Ordinal);
        var linked = await _h.OnePersonAsync(r.Intake, r.Auditor, Ct); // R-3958
        Assert.Contains("errors.hrm.case.export_own_request", (await _h.PostAsync(r.Auditor, $"{CaseRig.Cases}/{id}/exports/{export}/decide", new { approve = true, purpose = "release to counsel" }, Ct)).Body, StringComparison.Ordinal);
        await _h.UnlinkAsync(linked, Ct);
        var approved = await _h.PostAsync(r.Auditor, $"{CaseRig.Cases}/{id}/exports/{export}/decide", new { approve = true, purpose = "release to counsel" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        var list = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/exports", Ct);
        var file = list.Json.GetProperty("items")[0].GetProperty("fileId").GetGuid();
        var csv = await _h.GetAsync(r.Intake, $"/api/doc/attachments/{file}/content", Ct);
        Assert.True(csv.Status == HttpStatusCode.OK, csv.Body);
        Assert.Contains("# CONFIDENTIAL case record CASE-", csv.Body, StringComparison.Ordinal);
        Assert.Contains("Reason: Bundle for the tribunal hearing of 12 May", csv.Body, StringComparison.Ordinal);
        Assert.Contains("falsified overtime", csv.Body, StringComparison.Ordinal);
        Assert.Contains("Payroll extracts reviewed.", csv.Body, StringComparison.Ordinal);

        // The approver does not get the file; nothing goes through the kernel's export centre (its log would show administrators that the case exists).
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Auditor, $"/api/doc/attachments/{file}/content", Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from itg.export_jobs where entity_type like 'hrm.case%'"));
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.cases' and entity_id = $1 and action = 'export'", id) >= 1);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_exports set decided_by = requested_by where id = $1", Ct, export));

        // After the days the file is no longer served.
        _h.Clock.Advance(TimeSpan.FromDays(8));
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Intake, $"/api/doc/attachments/{file}/content", Ct)).Status);
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Trait("Requirement", "GHR-05")]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "FR-HRM-PRV-04")]
    [Fact]
    public async Task GHR_05_item_12_a_closed_case_is_purged_after_its_retention_only_without_a_legal_hold_and_its_chain_still_verifies()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var id = await r.OpenAsync(type, "Purge me: the summary of a closed matter.");
        var file = await UploadAsync(r.Intake, id);
        var carried = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes", new { text = "A note that will be destroyed.", fileIds = new[] { file } }, Ct);
        Assert.True(carried.Status == HttpStatusCode.Created, carried.Body);
        await r.MemberAsync(id, r.Decider, "decider");
        await r.MemberAsync(id, r.Auditor, "auditor");
        await r.DecideAsync(id, "upheld", r.Decider);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/close", new { reason = "Outcome communicated." }, Ct)).Status);
        var open = await r.OpenAsync(type, "An open case is never purged.");

        // The privacy tools: the respondent of the open case keeps their identity (the category blocks it); the complainant's copy holds no case raised by somebody else.
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Respondent);
        var holdings = await InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm")
            .HoldingsAsync(new PersonalDataSubject(person, [r.Respondent], [r.RespondentUser], r.HrAdmin), Ct));
        Assert.Equal("privacy.refused.case_open", holdings.Single(h => h.Category == "cases").Blocked);

        var hold = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = true, reason = "Litigation notice received" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.OK, hold.Body);
        await SettingAsync("hrm.erl.closed_case_retention_months", "1");
        try
        {
            _h.Clock.Advance(TimeSpan.FromDays(45));
            await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
            var worker = rig.Worker(extra: services =>
            {
                services.RemoveAll<IFileStore>();
                services.AddSingleton<IFileStore>(new LocalFolderFileStore(_h.FilesRoot)); // the worker destroys the files the API stored
            });
            await rig.QueueAsync("hrm.case_retention", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.cases where id = $1 and purged_at is not null", id)); // held

            // Review M5 (FR-XM-32): lifting the hold takes a reason and a second person; the database refuses a lift by anyone else's path.
            Assert.Contains("errors.hrm.case.reason_required", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = false }, Ct)).Body, StringComparison.Ordinal);
            await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(
                "update hrm.cases set legal_hold_at = null, legal_hold_by = null, legal_hold_reason = null, updated_by = $2 where id = $1", Ct, id, r.Intake));
            var asked = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = false, reason = "Litigation settled out of court" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            Assert.True(asked.Json.GetProperty("legalHold").GetBoolean());
            Assert.Contains("errors.hrm.case.hold_release_own", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = false, reason = "Again" }, Ct)).Body, StringComparison.Ordinal);
            var linked = await _h.OnePersonAsync(r.Intake, r.Auditor, Ct); // R-3958
            Assert.Contains("errors.hrm.case.hold_release_own", (await _h.PostAsync(r.Auditor, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = false, reason = "Agreed", purpose = "legal hold review" }, Ct)).Body, StringComparison.Ordinal);
            await _h.UnlinkAsync(linked, Ct);
            await rig.QueueAsync("hrm.case_retention", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.cases where id = $1 and purged_at is not null", id)); // still held while the lift waits
            var lifted = await _h.PostAsync(r.Auditor, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = false, reason = "Agreed: settled", purpose = "legal hold review" }, Ct);
            Assert.True(lifted.Status == HttpStatusCode.OK, lifted.Body);
            Assert.False(lifted.Json.GetProperty("legalHold").GetBoolean());
            Assert.Equal(3L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and kind = 'addendum'", id)); // set, asked, lifted: each in the chain

            // R-3094: a hold a person set on the file before (none can be set by hand any more) stays when the case lets its own go: the file is not destroyed and the case keeps its content.
            await _h.ExecAsync("update doc.files set legal_hold_reason = 'A court order ' || chr(9246) || ' ' || legal_hold_reason where id = $1 and legal_hold", Ct, file);
            await rig.QueueAsync("hrm.case_retention", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            Assert.Equal("clean A court order", await _h.ScalarAsync<string>("select status || ' ' || legal_hold_reason from doc.files where id = $1 and legal_hold", Ct, file));
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.cases where id = $1 and purged_at is not null", id));
            await _h.ExecAsync("update doc.files set legal_hold = false, legal_hold_reason = null where id = $1", Ct, file);
            await rig.QueueAsync("hrm.case_retention", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            var log = await _h.ScalarAsync<string>("select coalesce(string_agg(message, ' | ' order by created_at), '') from job.run_logs", Ct);
            Assert.True(await CountAsync("select count(*) from hrm.cases where id = $1 and purged_at is not null and summary = '\\x'::bytea and close_reason is null", id) == 1, log);
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and (body <> '\\x'::bytea or purged_at is null)", id));
            Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file)); // the case's own hold released, the file destroyed
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.cases where id = $1 and purged_at is not null", open)); // never an open case

            // What stays: the number, the statuses, the team and the chain's order, which still verifies; the content is gone and nothing more is taken.
            var read = await r.GetAsync(r.Intake, id);
            Assert.True(read.Status == HttpStatusCode.OK, read.Body);
            Assert.Equal(JsonValueKind.Null, read.Json.GetProperty("summary").ValueKind);
            Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct)).Json.GetProperty("intact").GetBoolean());
            Assert.Equal(HttpStatusCode.BadRequest, (await r.NoteAsync(r.Intake, id, "too late", "addendum", await NoteOfKindAsync(id, "note"))).Status);
            Assert.True(await CountAsync("select count(*) from aud.security_events where event_type = 'hrm.case.purged' and subject = 'hrm.case:' || $1::text", id) >= 1);
            // Review M3: no reason of the case is in the change log, before or after the purge (the log is never purged).
            Assert.Equal(0L, await CountAsync("""
                select count(*) from aud.change_log where entity_type like 'hrm.case%'
                and (changes::text like '%Litigation notice received%' or changes::text like '%Litigation settled out of court%' or changes::text like '%Outcome communicated.%')
                """));
            await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.cases set purged_at = null where id = $1", Ct, id));
            await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_notes set body = '\\x01'::bytea where case_id = $1", Ct, id));
        }
        finally
        {
            await SettingAsync("hrm.erl.closed_case_retention_months", "0");
            _h.Clock.Reset();
        }
    }

    [Trait("Requirement", "GHR-05")]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task GHR_05_item_12_a_persons_copy_holds_the_cases_they_raised_in_their_own_words_and_never_the_teams_work()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync(employeeMayRaise: true, intake: [r.Intake]);
        var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, summary = "My own words about the shift roster." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
        var id = raised.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.case_members set declared_no_conflict_at = added_at where case_id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Team assessment: roster rules applied correctly.")).Status);

        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Complainant);
        var section = await InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm")
            .ExportAsync(new PersonalDataSubject(person, [r.Complainant], [r.ComplainantUser], r.HrAdmin), Ct));
        var copy = JsonSerializer.Serialize(section.Tables.Where(t => t.Table == "hrm.cases").SelectMany(t => t.Rows));
        Assert.Contains("My own words about the shift roster.", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("Team assessment", JsonSerializer.Serialize(section), StringComparison.Ordinal);

        // The respondent of somebody else's case finds nothing of it in their copy.
        var other = await r.OpenAsync(await r.TypeAsync(), "Somebody else's account of the incident.");
        var respondentPerson = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Respondent);
        var theirs = await InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm")
            .ExportAsync(new PersonalDataSubject(respondentPerson, [r.Respondent], [r.RespondentUser], r.HrAdmin), Ct));
        Assert.DoesNotContain("Somebody else's account", JsonSerializer.Serialize(theirs), StringComparison.Ordinal);
        Assert.DoesNotContain(other.ToString(), JsonSerializer.Serialize(theirs), StringComparison.Ordinal);
    }

    /// <summary>A clean file of the case uploaded by a member (a sensitive file of owner type hrm.cases).</summary>
    private async Task<Guid> UploadAsync(Guid user, Guid caseId)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("hrm.cases"), "OwnerType" }, { new StringContent(caseId.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" },
        };
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 witness statement")) { Headers = { ContentType = new("application/pdf") } }, "File", "statement.pdf");
        using var uploaded = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var body = await uploaded.Content.ReadAsStringAsync(Ct);
        Assert.True(uploaded.StatusCode == HttpStatusCode.Created, body);
        var file = JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
        await _h.ExecAsync("update doc.files set status = 'clean' where id = $1 and status <> 'clean'", Ct, file);
        return file;
    }

    /// <summary>The text of a file of the case as poppler's <c>pdftotext</c> reads it (test machines only; CI installs poppler-utils, as for S1.19b).</summary>
    private async Task<string> PdfTextAsync(Guid user, Guid file)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        var bytes = await client.GetByteArrayAsync(new Uri($"/api/doc/attachments/{file}/content", UriKind.Relative), Ct);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(bytes, 0, 4), StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), "case-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, bytes, Ct);
        try
        {
            var start = new ProcessStartInfo("pdftotext") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false };
            start.ArgumentList.Add(path);
            start.ArgumentList.Add("-");
            using var process = Process.Start(start)!;
            var text = await process.StandardOutput.ReadToEndAsync(Ct);
            await process.WaitForExitAsync(Ct);
            return text.Replace('\n', ' ');
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }
}
