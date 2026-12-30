#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// Employee-relations cases through the real API, access engine, workflow engine and PostgreSQL (slice S1.72a Build items 1 to 7; FR-HRM-ERL-01 to -03, BR-14,
/// FR-XM-05, FR-XM-28 to -32): access by declared membership only ("not found" for everybody else, an HR administrator included), the designated auditor with a
/// purpose and the access log, the tamper-evident note chain found broken when the table is edited as its owner, the decision through the workflow with its
/// subjects, the employee's own grievance, stage deadlines that only warn, and neutral notices.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CaseTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "cas");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task FR_HRM_ERL_01_G12_hr_is_told_at_most_once_a_week_when_nobody_is_left_to_take_in_a_kind_of_complaint()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync(employeeMayRaise: true, intake: [r.Investigator]);
        Task<long> Told() => CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.case.no_intake' and aggregate_id = $1", type);
        async Task CheckAsync()
        {
            await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
            await rig.QueueAsync("hrm.case_intake_check", ct: Ct);
            await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        }

        await CheckAsync();
        Assert.Equal(0L, await Told()); // somebody takes it in
        await _h.ExecAsync("update hrm.employments set status = 'separated' where user_ref = $1", Ct, r.Investigator);
        await CheckAsync();
        await CheckAsync();
        Assert.Equal(1L, await Told());
        var payload = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.case.no_intake' and aggregate_id = $1", Ct, type);
        Assert.Contains("Grievance", payload, StringComparison.Ordinal); // the kind's name only, never a case or a person
        Assert.DoesNotContain(r.Investigator.ToString(), payload, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_01_BR_14_only_declared_members_see_a_case_everybody_else_gets_not_found()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var id = await r.OpenAsync(type);
        Assert.StartsWith("CASE-", await _h.ScalarAsync<string>("select case_no from hrm.cases where id = $1", Ct, id), StringComparison.Ordinal);

        // The owner declared at opening and reads the case; the summary is sealed at rest.
        var owner = await r.GetAsync(r.Intake, id);
        Assert.True(owner.Status == HttpStatusCode.OK, owner.Body);
        Assert.Equal("Repeated shouting at the complainant in the store room.", owner.Text("summary"));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.cases where id = $1 and position(convert_to('shouting', 'UTF8') in summary) > 0", id));

        // An invited member sees only the invitation (number, type, role, parties) until they declare no conflict.
        await r.MemberAsync(id, r.Investigator, "investigator", declare: false);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.Investigator, id)).Status);
        var invitations = await _h.GetAsync(r.Investigator, "/api/hrm/my/case-invitations", Ct);
        Assert.True(invitations.Status == HttpStatusCode.OK, invitations.Body);
        Assert.Contains("\"respondent\"", invitations.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shouting", invitations.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.Investigator, id)).Status);

        // Not found, never forbidden, for everybody else: the HR administrator of the baseline role, the line manager of both parties, the parties, the masked roles.
        foreach (var outsider in new[] { r.HrAdmin, r.ManagerUser, r.ComplainantUser, r.RespondentUser, await _h.UserAsync(Ct, null, "auditor"), await _h.UserAsync(Ct, null, "payroll_approver") })
        {
            foreach (var path in new[] { $"{CaseRig.Cases}/{id}", $"{CaseRig.Cases}/{id}/notes", $"{CaseRig.Cases}/{id}/members", $"{CaseRig.Cases}/{id}/stage-log", $"{CaseRig.Cases}/{id}/verify" })
            {
                var answer = await _h.GetAsync(outsider, path, Ct);
                Assert.True(answer.Status == HttpStatusCode.NotFound, path + " " + answer.Body);
            }

            Assert.Equal(HttpStatusCode.NotFound, (await r.NoteAsync(outsider, id, "let me in")).Status);
            var list = await _h.GetAsync(outsider, $"{CaseRig.Cases}?companyId={r.Org.Company}", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            Assert.DoesNotContain(id.ToString(), list.Body, StringComparison.Ordinal);
        }

        // A party can never be put on the team, by the service or straight into the table (the database refuses it).
        var party = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members", new { userId = r.RespondentUser, role = "investigator" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, party.Status);
        Assert.Contains("errors.hrm.case.party_member", party.Body, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("""
            insert into hrm.case_members (id, company_id, case_id, user_id, role, added_by, added_at, created_at, created_by, updated_at, updated_by)
            select $1, company_id, id, $2, 'committee', $3, now(), now(), $3, now(), $3 from hrm.cases where id = $4
            """, Ct, Guid.CreateVersion7(), r.ComplainantUser, r.Intake, id));
        Assert.Equal("ck_case_members_party", refused.ConstraintName);

        // A member who declares a conflict leaves the team and never sees the case.
        await r.MemberAsync(id, r.Decider, "decider", declare: false);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = false, reason = "I manage the respondent's spouse" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.Decider, id)).Status);

        // Every read of case content is in the access log with the case and how the reader sees it; the list shows no content.
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.cases' and entity_id = $1 and actor_user_id = $2 and view_scope like '%as:member:investigator%'", id, r.Investigator) >= 1);
        var mine = await _h.GetAsync(r.Investigator, $"{CaseRig.Cases}?companyId={r.Org.Company}", Ct);
        Assert.Contains(id.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shouting", mine.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "BR-14")]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task BR_14_a_designated_auditor_reads_with_a_purpose_every_read_is_logged_and_writes_nothing()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Spoke with the store manager.")).Status);

        var bare = await r.GetAsync(r.Auditor, id);
        Assert.Equal(HttpStatusCode.BadRequest, bare.Status);
        Assert.Contains("errors.hrm.case.purpose_required", bare.Body, StringComparison.Ordinal);
        var read = await r.GetAsync(r.Auditor, id, "annual case-handling audit");
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Equal("auditor", read.Text("viewAs"));
        var notes = await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}/{id}/notes?purpose=annual%20case-handling%20audit", Ct);
        Assert.Contains("Spoke with the store manager.", notes.Body, StringComparison.Ordinal);
        Assert.Equal(2L, await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.cases' and entity_id = $1 and actor_user_id = $2 and purpose = 'annual case-handling audit'", id, r.Auditor));

        var write = await r.NoteAsync(r.Auditor, id, "auditor's note");
        Assert.Equal(HttpStatusCode.Forbidden, write.Status);
        Assert.Contains("errors.hrm.case.read_only", write.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}/{id}/verify", Ct)).Status);
        var audited = await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}?asAuditor=true&companyId={r.Org.Company}", Ct);
        Assert.Contains(id.ToString(), audited.Body, StringComparison.Ordinal);

        // The auditor permission is not a backdoor for a party.
        var partyAuditor = await _h.RoleAsync(Ct, ["hrm.cases.audit"], [("*", "all")]);
        await _h.AssignAsync(r.RespondentUser, partyAuditor, null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.RespondentUser, id, "curious")).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "FR-XM-05")]
    [Fact]
    public async Task FR_HRM_ERL_01_notes_are_chained_by_hash_and_an_edit_or_removal_as_the_table_owner_is_found()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        var first = await r.NoteAsync(r.Intake, id, "First interview held.");
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Second interview held.")).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Witness statement taken.")).Status);
        var intact = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct);
        Assert.True(intact.Json.GetProperty("intact").GetBoolean(), intact.Body);
        Assert.Equal(3, intact.Json.GetProperty("notes").GetInt32());
        Assert.Equal(3L, await CountAsync("select notes_count::bigint from hrm.cases where id = $1", id));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and position(convert_to('interview', 'UTF8') in body) > 0", id)); // sealed

        // No path changes or removes a note, and the database refuses a note that does not continue the chain.
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_notes set kind = case when kind = 'note' then 'addendum' else 'note' end where case_id = $1", Ct, id));
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_notes set body = body || '\\x00'::bytea where case_id = $1", Ct, id)); // S1.72b: only a purge empties a body
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.case_notes where case_id = $1", Ct, id));
        var forged = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("""
            insert into hrm.case_notes (id, company_id, case_id, seq, kind, captured_at, body, file_ids, prev_hash, hash, created_at, created_by)
            select $1, company_id, id, 4, 'note', now(), '\x00'::bytea, '[]'::jsonb, sha256('\x01'::bytea), sha256('\x02'::bytea), now(), $2 from hrm.cases where id = $3
            """, Ct, Guid.CreateVersion7(), r.Intake, id));
        Assert.Equal("ck_case_notes_chain", forged.ConstraintName);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.cases set notes_count = 2 where id = $1", Ct, id)); // the head moves only with a note

        // The table's owner turns the guards off and edits the second note: the verification names it and records a security event.
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "update hrm.case_notes set body = body || '\\x00'::bytea where case_id = $1 and seq = 2", Ct, id);
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes enable trigger user", Ct);
        }

        var broken = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct);
        Assert.False(broken.Json.GetProperty("intact").GetBoolean(), broken.Body);
        Assert.Equal(2, broken.Json.GetProperty("firstBrokenSeq").GetInt32());
        Assert.Equal("row_changed", broken.Text("problem"));
        Assert.True(await CountAsync("select count(*) from aud.security_events where event_type = 'hrm.case.chain_broken'") >= 1);
        Assert.Equal(0L, await CountAsync("select count(*) from aud.security_events where event_type = 'hrm.case.chain_broken' and severity <> 'critical'"));
        Assert.DoesNotContain("interview", broken.Body, StringComparison.Ordinal); // findings carry numbers, never text

        // On another case, the owner removes the last note: every remaining link holds, the case's head does not.
        var other = await r.OpenAsync(await r.TypeAsync());
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, other, "Only note one.")).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, other, "Only note two.")).Status);
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "delete from hrm.case_notes where case_id = $1 and seq = 2", Ct, other);
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes enable trigger user", Ct);
        }

        var tail = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{other}/verify", Ct);
        Assert.Equal("head_mismatch", tail.Text("problem"));

        // Review M7 (R-1209): the owner removes the last note and rewrites the case's head to match the note before it: every link and the head agree, but the
        // head carries no seal of the customer's key (kept outside the database), so the check still finds it.
        var third = await r.OpenAsync(await r.TypeAsync());
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, third, "Kept note.")).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, third, "Removed note.")).Status);
        Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{third}/verify", Ct)).Json.GetProperty("intact").GetBoolean());
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "alter table hrm.cases disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "delete from hrm.case_notes where case_id = $1 and seq = 2", Ct, third);
            await AccessHarness.ExecAsync(owner, "update hrm.cases set notes_count = 1, notes_head_hash = (select hash from hrm.case_notes where case_id = $1 and seq = 1) where id = $1", Ct, third);
            await AccessHarness.ExecAsync(owner, "alter table hrm.cases enable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "alter table hrm.case_notes enable trigger user", Ct);
        }

        var rewritten = await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{third}/verify", Ct);
        Assert.False(rewritten.Json.GetProperty("intact").GetBoolean(), rewritten.Body);
        Assert.Equal("head_unsealed", rewritten.Text("problem"));

        // The daily integrity job finds both and tells the owners, with the neutral notice only.
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.case_chain_verify", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.True(await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.case.attention' and aggregate_id = any($1) and payload->>'user_id' = $2::text",
            new[] { id, other }, r.Intake) >= 2);
        Assert.True(await CountAsync("select count(*) from aud.security_events where event_type = 'hrm.case.chain_broken'") >= 3);
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "FR-XM-32")]
    [Trait("Requirement", "FR-XM-05")]
    [Fact]
    public async Task FR_XM_32_a_decision_goes_through_the_workflow_to_the_designated_decider_never_a_party_or_the_owner_and_a_decided_case_takes_only_addenda()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync(secondStep: true));
        await r.MemberAsync(id, r.Decider, "decider");
        await r.MemberAsync(id, r.SecondDecider, "decider");
        var note = await r.NoteAsync(r.Intake, id, "Findings: the complaint is supported by two witnesses.");
        Assert.Equal(HttpStatusCode.Created, note.Status);

        // The owner cannot name themself or a non-decider; a second step needs a second, different decider.
        var self = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "R", deciderUserId = r.Intake, secondDeciderUserId = r.SecondDecider }, Ct);
        Assert.Contains("errors.hrm.case.decider_invalid", self.Body, StringComparison.Ordinal);
        var same = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "R", deciderUserId = r.Decider, secondDeciderUserId = r.Decider }, Ct);
        Assert.Contains("errors.hrm.case.second_decider_invalid", same.Body, StringComparison.Ordinal);
        var unknown = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "dismissed", reasons = "R", deciderUserId = r.Decider, secondDeciderUserId = r.SecondDecider }, Ct);
        Assert.Contains("errors.hrm.case.outcome_invalid", unknown.Body, StringComparison.Ordinal);
        var proposed = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "Two witnesses support it.", deciderUserId = r.Decider, secondDeciderUserId = r.SecondDecider }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        Assert.Equal("decision_pending", proposed.Text("status"));

        // The parties are never named to the workflow engine (review H1: its monitor would show them); its title carries the number only.
        var instance = proposed.Json.GetProperty("workflowInstanceId").GetGuid();
        var subjects = await _h.ScalarAsync<Guid[]>("select subject_user_ids from wf.workflow_instances where id = $1", Ct, instance);
        Assert.DoesNotContain(r.ComplainantUser, subjects);
        Assert.DoesNotContain(r.RespondentUser, subjects);
        var (step1, assignee1) = await r.DecisionTaskAsync(id);
        Assert.Equal(r.Decider, assignee1);
        var inbox = await _h.GetAsync(r.Decider, $"/api/wf/tasks/{step1}", Ct);
        Assert.True(inbox.Status == HttpStatusCode.OK, inbox.Body);
        Assert.Contains(await _h.ScalarAsync<string>("select case_no from hrm.cases where id = $1", Ct, id), inbox.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shouting", inbox.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("witnesses", inbox.Body, StringComparison.Ordinal);

        // Nobody but the named decider decides: not the owner, not a party, not the HR administrator.
        foreach (var other in new[] { r.Intake, r.RespondentUser, r.HrAdmin })
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(other, $"/api/wf/tasks/{step1}/approve", new { comment = "not mine" }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{step1}/approve", new { comment = "Agreed" }, Ct)).Status);
        Assert.Equal("decision_pending", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
        var (step2, assignee2) = await r.DecisionTaskAsync(id);
        Assert.Equal(r.SecondDecider, assignee2);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.SecondDecider, $"/api/wf/tasks/{step2}/approve", new { comment = "Agreed too" }, Ct)).Status);
        Assert.Equal("decided|upheld", await _h.ScalarAsync<string>("select status || '|' || outcome from hrm.cases where id = $1", Ct, id));

        // The decision is on the chain; nothing else was applied (no employment event, separation or pay input for the respondent).
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and kind = 'decision'", id));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and kind = 'proposal'", id));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.separations where employment_id = $1", r.Respondent));
        Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct)).Json.GetProperty("intact").GetBoolean());

        // FR-XM-05: a decided case takes only addenda; what it is about and its outcome never change.
        var late = await r.NoteAsync(r.Intake, id, "One more thing.");
        Assert.Contains("errors.hrm.case.not_open", late.Body, StringComparison.Ordinal);
        var firstNote = note.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Correction: three witnesses, not two.", "addendum", firstNote)).Status);
        var changed = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.cases set outcome = 'not_upheld' where id = $1", Ct, id));
        Assert.Equal("ck_cases_rules", changed.ConstraintName);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.cases where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/close", new { reason = "Outcome communicated" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Correction after closing.", "addendum", firstNote)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members", new { userId = r.Investigator, role = "investigator" }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_XM_32_a_rejected_proposal_reopens_the_case_and_a_returned_one_is_proposed_again_as_a_new_request()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        await r.MemberAsync(id, r.Decider, "decider");
        var first = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "Weak.", deciderUserId = r.Decider }, Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var (task, _) = await r.DecisionTaskAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{task}/return", new { comment = "Interview the second witness first" }, Ct)).Status);
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Second witness interviewed.")).Status);

        var again = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "not_upheld", reasons = "Not supported.", deciderUserId = r.Decider }, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.NotEqual(first.Json.GetProperty("workflowInstanceId").GetGuid(), again.Json.GetProperty("workflowInstanceId").GetGuid());
        var (task2, _) = await r.DecisionTaskAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{task2}/reject", new { comment = "Look again" }, Ct)).Status);
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and kind = 'decision'", id));

        // The decider leaves the team while nothing is pending: a new proposal naming them is refused.
        var member = await _h.ScalarAsync<Guid>("select id from hrm.case_members where case_id = $1 and user_id = $2", Ct, id, r.Decider);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members/{member}/remove", new { reason = "Moved to another role" }, Ct)).Status);
        var gone = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "R", deciderUserId = r.Decider }, Ct);
        Assert.Contains("errors.hrm.case.decider_invalid", gone.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.Decider, id)).Status);
    }

    /// <summary>
    /// X2 (R-3480): who raises a matter can say that it is about somebody of HR. The person named is a party: another of the intake takes it in, or a designated auditor when nobody of the intake may, and
    /// the one named is on no team, gets no notice and finds nothing.
    /// </summary>
    [Trait("Requirement", "FR-HRM-ERL-03")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task X2_R3480_FR_HRM_ERL_03_a_matter_about_somebody_of_HR_goes_to_somebody_else(bool another)
    {
        var r = await CaseRig.CreateAsync(_h);
        var (named, namedUser) = await r.Org.HireAsync("employee");
        await _h.AssignAsync(namedUser, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var type = await r.TypeAsync(employeeMayRaise: true, intake: another ? [namedUser, r.Investigator] : [namedUser]);

        var people = await _h.GetAsync(r.ComplainantUser, $"/api/hrm/my/cases/hr-people?employmentId={r.Complainant}", Ct);
        Assert.True(people.Status == HttpStatusCode.OK, people.Body);
        var listed = people.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ComplainantUser, $"/api/hrm/my/cases/hr-people?employmentId={r.Respondent}", Ct)).Status); // only for one's own employment
        Assert.Contains(listed, p => p.GetProperty("employmentId").GetGuid() == named && !string.IsNullOrEmpty(p.GetProperty("name").GetString()));
        Assert.DoesNotContain(listed, p => p.GetProperty("employmentId").GetGuid() == r.Complainant);
        Assert.DoesNotContain(listed, p => p.GetProperty("employmentId").GetGuid() == r.Respondent); // neither in HR nor in the intake
        Assert.All(listed, p => Assert.Equal(["employeeNo", "employmentId", "name"], p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));

        var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, employmentId = r.Complainant, respondentEmploymentId = named, summary = "About how I was treated in HR." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
        var id = raised.Json.GetProperty("id").GetGuid();
        var owner = await _h.ScalarAsync<Guid>("select owner_user_id from hrm.cases where id = $1", Ct, id);
        Assert.NotEqual(namedUser, owner);
        Assert.True(another ? owner == r.Investigator : await _h.ScalarAsync<bool>("""
            select exists (select 1 from iam.user_roles ur join iam.role_permissions rp on rp.role_id = ur.role_id join iam.permissions p on p.id = rp.permission_id where ur.user_id = $1 and p.code = 'hrm.cases.audit')
            """, Ct, owner));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.case_members where case_id = $1 and user_id = $2", Ct, id, namedUser));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where aggregate_id = $1 and payload->>'user_id' = $2::text", Ct, id, namedUser));
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(namedUser, id)).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(namedUser, "/api/hrm/my/case-invitations", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(owner, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
        Assert.False((await _h.PostAsync(owner, $"{CaseRig.Cases}/{id}/members", new { userId = namedUser, role = "investigator" }, Ct)).Status == HttpStatusCode.Created);
    }

    /// <summary>X2 (review point R-3775): a designated auditor of cases finds the entries of cases in the logs, except those of a case they are a party to; another auditor finds them all.</summary>
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task X2_R3775_the_logs_follow_the_rule_for_parties_of_a_case()
    {
        var r = await CaseRig.CreateAsync(_h);
        var logs = await _h.RoleAsync(Ct, ["hrm.cases.audit", "aud.changes.view", "aud.access_log.view", "aud.history.view", "aud.export"], [("*", "all")]);
        var (named, namedUser) = await r.Org.HireAsync("employee");
        var second = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, named);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, named, second); // the person's other user counts as they do
        var (neutral, _) = (await _h.UserAsync(Ct), 0);
        foreach (var user in new[] { second, neutral })
        {
            await _h.AssignAsync(user, logs, null, _h.Today.AddDays(-1), null, Ct);
        }

        var type = await r.TypeAsync(employeeMayRaise: true, intake: [r.Investigator]);
        async Task<Guid> RaisedAsync(Guid respondent)
        {
            var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, employmentId = r.Complainant, respondentEmploymentId = respondent, summary = "How I was treated." }, Ct);
            Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
            var id = raised.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.Investigator, id)).Status); // an entry of the access log
            return id;
        }

        var (about, another) = (await RaisedAsync(named), await RaisedAsync(r.Respondent));
        async Task<List<bool>> FoundAsync(Guid reader, Guid id)
        {
            var member = await _h.ScalarAsync<Guid>("select id from hrm.case_members where case_id = $1 limit 1", Ct, id);
            var found = new List<bool>();
            foreach (var path in new[]
            {
                $"/api/aud/changes?entityType=hrm.cases&entityId={id}", $"/api/aud/changes?entityType=hrm.case_members&entityId={member}", $"/api/aud/export?entityType=hrm.cases&entityId={id}",
                $"/api/aud/access-log?entityType=hrm.cases&entityId={id}",
            })
            {
                var answer = await _h.GetAsync(reader, path, Ct);
                Assert.True(answer.Status == HttpStatusCode.OK, path + answer.Body);
                found.Add(answer.Body.Contains(id.ToString(), StringComparison.Ordinal) || answer.Body.Contains(member.ToString(), StringComparison.Ordinal));
            }

            var history = await _h.GetAsync(reader, $"/api/aud/history/hrm.cases/{id}", Ct);
            found.Add(history.Status == HttpStatusCode.OK && history.Body.Contains("create", StringComparison.Ordinal));
            return found;
        }

        Assert.All(await FoundAsync(second, about), Assert.False);
        Assert.All((await FoundAsync(second, another)).Take(4), Assert.True);
        Assert.All((await FoundAsync(neutral, about)).Take(4), Assert.True);
        _ = namedUser;
    }

    [Trait("Requirement", "BR-14")]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task FR_HRM_ERL_01_an_employee_raises_a_grievance_the_intake_takes_it_in_and_the_raiser_sees_only_its_status()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync(employeeMayRaise: true, intake: [r.Investigator]);
        var types = await _h.GetAsync(r.ComplainantUser, "/api/hrm/case-types/raisable", Ct);
        Assert.Contains(type.ToString(), types.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Investigator.ToString(), types.Body, StringComparison.Ordinal); // who takes cases in is not shown

        var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, respondentEmploymentId = r.Respondent, summary = "My supervisor shouts at me." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
        var id = raised.Json.GetProperty("id").GetGuid();
        Assert.DoesNotContain("shouts", raised.Body, StringComparison.Ordinal);
        Assert.Equal(r.Investigator, await _h.ScalarAsync<Guid>("select owner_user_id from hrm.cases where id = $1", Ct, id));
        Assert.Equal(r.Complainant, await _h.ScalarAsync<Guid>("select complainant_employment_id from hrm.cases where id = $1", Ct, id));

        var mine = await _h.GetAsync(r.ComplainantUser, "/api/hrm/my/cases", Ct);
        Assert.Contains(id.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shouts", mine.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.ComplainantUser, id)).Status);

        // The intake person is told neutrally and opens the case once they declare.
        var notice = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.case.attention' and aggregate_id = $1 and payload->>'user_id' = $2::text", Ct, id, r.Investigator);
        Assert.DoesNotContain("shouts", notice, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Complainant.ToString(), notice, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
        Assert.Equal("My supervisor shouts at me.", (await r.GetAsync(r.Investigator, id)).Text("summary"));

        // A type the employee may not raise, and a type without anyone to take it in, are refused.
        var hrOnly = await r.TypeAsync();
        Assert.Contains("errors.hrm.case.type_invalid", (await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = hrOnly, summary = "x" }, Ct)).Body, StringComparison.Ordinal);
        var noIntake = await r.TypeAsync(employeeMayRaise: true);
        Assert.Contains("errors.hrm.case.no_intake", (await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = noIntake, summary = "x" }, Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Fact]
    public async Task FR_HRM_ERL_02_a_missed_stage_deadline_warns_the_owner_once_and_changes_nothing_else()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync(firstDeadlineDays: 3));
        var due = new DateTimeOffset(DateTime.SpecifyKind(await _h.ScalarAsync<DateTime>("select stage_due_at from hrm.cases where id = $1", Ct, id), DateTimeKind.Utc));
        Assert.True(due > _h.Clock.UtcNow.AddDays(3) && due <= _h.Clock.UtcNow.AddDays(4), due.ToString("O"));
        var undated = await r.OpenAsync(await r.TypeAsync());
        Assert.True(await _h.ScalarAsync<bool>("select stage_due_at is null from hrm.cases where id = $1", Ct, undated)); // no deadline unless the type sets one

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.case_deadlines", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.case.deadline_passed' and aggregate_id = $1", id));

        _h.Clock.Advance(TimeSpan.FromDays(5));
        await rig.QueueAsync("hrm.case_deadlines", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        await rig.QueueAsync("hrm.case_deadlines", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.case.deadline_passed' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, r.Intake));
        Assert.Equal("open|intake", await _h.ScalarAsync<string>("select status || '|' || stage from hrm.cases where id = $1", Ct, id));

        // Moving on: the next stage without a reason; skipping or going back needs one; each move is in the stage log.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { }, Ct)).Status);
        Assert.Contains("errors.hrm.case.reason_required", (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { to = "intake" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/stage", new { to = "intake", reason = "New allegation" }, Ct)).Status);
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.case_stage_log where case_id = $1", id));
        Assert.True(await _h.ScalarAsync<bool>("select stage_warned_at is null from hrm.cases where id = $1", Ct, id)); // a new stage, a new warning
    }

    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task BR_14_a_standard_case_may_be_seen_by_the_raiser_s_line_manager_only_where_the_type_says_so_and_never_a_restricted_one()
    {
        var r = await CaseRig.CreateAsync(_h);
        var standard = await r.OpenAsync(await r.TypeAsync(confidentiality: "standard", lineManagerSees: true));
        var view = await r.GetAsync(r.ManagerUser, standard);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        Assert.Equal("line_manager", view.Text("viewAs"));
        Assert.Equal(HttpStatusCode.Forbidden, (await r.NoteAsync(r.ManagerUser, standard, "manager's note")).Status);
        var plain = await r.OpenAsync(await r.TypeAsync(confidentiality: "standard"));
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.ManagerUser, plain)).Status);
        var restricted = await _h.PostAsync(r.Intake, "/api/hrm/case-types", new
        {
            companyId = r.Org.Company, code = "x" + Guid.NewGuid().ToString("N")[..8], name = new { en = "X", ur = "ایکس" }, kind = "complaint", confidentiality = "restricted",
            stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "done", name = new { en = "Done", ur = "مکمل" } } },
            routing = new { lineManagerSees = true },
        }, Ct);
        Assert.Contains("errors.hrm.case_type.routing_invalid", restricted.Body, StringComparison.Ordinal);

        // A type version never changes in the database; a new version supersedes it and the open case keeps its own.
        var type = await _h.ScalarAsync<Guid>("select type_id from hrm.cases where id = $1", Ct, standard);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.case_types set confidentiality = 'restricted' where id = $1", Ct, type));
        var next = await _h.PostAsync(r.Intake, $"/api/hrm/case-types/{type}/versions", new
        {
            kind = "grievance", name = new { en = "Grievance v2", ur = "شکایت 2" }, confidentiality = "restricted",
            stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "done", name = new { en = "Done", ur = "مکمل" } } }, routing = new { },
        }, Ct);
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.case_types where id = $1", Ct, type));
        Assert.Equal(type, await _h.ScalarAsync<Guid>("select type_id from hrm.cases where id = $1", Ct, standard));
    }

    [Trait("Requirement", "FR-KRN-TEN-12")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public void BR_14_a_support_grant_never_reaches_a_case()
    {
        Assert.Contains("/api/hrm/cases", Erp.Kernel.Api.Access.SupportGrantGate.DeniedPrefixes);
        Assert.Contains("/api/hrm/my", Erp.Kernel.Api.Access.SupportGrantGate.DeniedPrefixes);
    }

    /// <summary>X2 (review point R-3775): the entries of a case's files follow the entries of the case in both logs and in the record's history.</summary>
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task X2_R3775_the_entries_of_a_file_follow_the_case_in_both_logs()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        var file = await UploadAsync(r.Intake, id);
        await _h.ExecAsync("update doc.files set status = 'clean' where id = $1", Ct, file);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Intake, $"/api/doc/attachments/{file}/content", Ct)).Status); // an entry of the access log
        string[] rights = ["aud.changes.view", "aud.access_log.view", "aud.history.view", "aud.export"];
        var (logs, withCases) = (await _h.RoleAsync(Ct, rights, [("*", "all")]), await _h.RoleAsync(Ct, [.. rights, "hrm.cases.audit"], [("*", "all")]));
        async Task<Guid> ReaderAsync(Guid role, Guid? user = null)
        {
            var reader = user ?? await _h.UserAsync(Ct);
            await _h.AssignAsync(reader, role, null, _h.Today.AddDays(-1), null, Ct);
            return reader;
        }

        async Task<bool[]> FoundAsync(Guid reader)
        {
            var found = new List<bool>();
            foreach (var path in new[] { "changes", "export", "access-log" })
            {
                var answer = await _h.GetAsync(reader, $"/api/aud/{path}?entityType=doc.files&entityId={file}", Ct);
                Assert.True(answer.Status == HttpStatusCode.OK, path + answer.Body);
                found.Add(answer.Body.Contains(file.ToString(), StringComparison.Ordinal));
            }

            var history = await _h.GetAsync(reader, $"/api/aud/history/doc.files/{file}", Ct);
            found.Add(history.Status == HttpStatusCode.OK && history.Body.Contains("create", StringComparison.Ordinal));
            return [.. found];
        }

        Assert.All((await FoundAsync(await ReaderAsync(withCases))).Take(3), Assert.True); // a designated auditor of cases
        Assert.All(await FoundAsync(await ReaderAsync(logs)), Assert.False); // the logs alone
        Assert.All(await FoundAsync(await ReaderAsync(withCases, r.RespondentUser)), Assert.False); // a party
    }

    private async Task<Guid> UploadAsync(Guid user, Guid caseId)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("hrm.cases"), "OwnerType" }, { new StringContent(caseId.ToString()), "OwnerId" }, { new StringContent("false"), "IsSensitive" },
        };
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 statement")) { Headers = { ContentType = new("application/pdf") } }, "File", "statement.pdf");
        using var uploaded = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var body = await uploaded.Content.ReadAsStringAsync(Ct);
        Assert.True(uploaded.StatusCode == HttpStatusCode.Created, body);
        return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task FR_HRM_ERL_01_a_note_carries_only_clean_files_of_its_case_and_puts_them_on_legal_hold()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        var file = await UploadAsync(r.Intake, id);
        Assert.True(await _h.ScalarAsync<bool>("select is_sensitive from doc.files where id = $1", Ct, file)); // every case file is sensitive

        // Waiting for the scan: refused; once clean: carried and held.
        await _h.ExecAsync("update doc.files set status = 'uploading' where id = $1", Ct, file);
        var waiting = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes", new { text = "Statement attached.", fileIds = new[] { file } }, Ct);
        Assert.Contains("errors.hrm.case.files_invalid", waiting.Body, StringComparison.Ordinal);
        await _h.ExecAsync("update doc.files set status = 'clean' where id = $1", Ct, file);
        var carried = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes", new { text = "Statement attached.", fileIds = new[] { file } }, Ct);
        Assert.True(carried.Status == HttpStatusCode.Created, carried.Body);
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, file));

        // A non-member cannot read the case's files.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.HrAdmin, $"/api/doc/attachments/{file}/content", Ct)).Status);
    }
}
