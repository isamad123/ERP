#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// The findings of the fresh review of S1.72a (<c>docs/reviews/S1.72-review.md</c>, R-1209) through the real API, access engine, workflow engine, audit log and
/// PostgreSQL: the workflow monitor and the audit logs show kernel administrators nothing of a case's people (H1, M8), a late decision stays with its named
/// decider and delegations do not reach it (M1, M3), a case is never left without an owner (M2), a party is recognised by the person and a leaver loses access
/// (M4, M5), the privacy planner sees cases (M6), and an auditor gives a purpose for the team and the stage log (L1).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CaseReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "cas");

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    /// <summary>The company's date (Asia/Karachi), which the services count days by; the harness's own <c>Today</c> is the UTC date and differs from it for five hours of every day.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Trait("Requirement", "BR-14")]
    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Fact]
    public async Task BR_14_kernel_administrators_see_no_party_value_comment_or_team_of_a_case_in_the_workflow_monitor_or_the_audit_logs()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        await r.MemberAsync(id, r.Decider, "decider");
        await r.MemberAsync(id, r.Investigator, "investigator");
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.Investigator, id)).Status); // an access-log row of the case
        var proposed = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision", new { outcome = "upheld", reasons = "Supported.", deciderUserId = r.Decider }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        var instance = proposed.Json.GetProperty("workflowInstanceId").GetGuid();
        var (task, _) = await r.DecisionTaskAsync(id);

        async Task NothingInTheTablesAsync(Guid reader)
        {
            foreach (var path in new[] { "/api/wf/workflow-instances", "/api/wf/workflow-tasks", "/api/wf/workflow-history" })
            {
                var after = string.Empty;
                for (var page = 0; page < 50; page++)
                {
                    var answer = await _h.GetAsync(reader, path + "?limit=200" + after, Ct);
                    if (answer.Status is HttpStatusCode.Forbidden)
                    {
                        break;
                    }

                    Assert.True(answer.Status == HttpStatusCode.OK, path + " " + answer.Body);
                    Assert.False(answer.Body.Contains(instance.ToString(), StringComparison.Ordinal), path + " answers a confidential request");
                    if (answer.Json.TryGetProperty("next", out var next) && next.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        after = "&after=" + next.GetString();
                        continue;
                    }

                    break;
                }
            }

            foreach (var path in new[] { $"/api/wf/workflow-instances/{instance}", $"/api/wf/workflow-tasks/{task}" })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, path, Ct)).Status);
            }

            foreach (var path in new[] { $"/api/aud/changes?entityType=wf.workflow_instances&entityId={instance}", $"/api/aud/changes?entityType=wf.workflow_tasks&entityId={task}" })
            {
                var log = await _h.GetAsync(reader, path, Ct);
                Assert.True(log.Status is HttpStatusCode.Forbidden || !log.Body.Contains("occurredAt", StringComparison.Ordinal), path + " " + log.Body);
            }

            foreach (var path in new[] { $"/api/aud/history/wf.workflow_instances/{instance}", $"/api/aud/history/wf.workflow_tasks/{task}" })
            {
                Assert.True((await _h.GetAsync(reader, path, Ct)).Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, path);
            }
        }

        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        string[] people = [r.ComplainantUser.ToString(), r.RespondentUser.ToString(), r.Decider.ToString(), r.Investigator.ToString()];
        foreach (var reader in new[] { admin, auditor })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(reader, id)).Status);
            var detail = await _h.GetAsync(reader, $"/api/wf/instances/{instance}", Ct);
            Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
            Assert.Equal(0, detail.Json.GetProperty("request").GetProperty("subjectUserIds").GetArrayLength());
            Assert.Empty(detail.Json.GetProperty("request").GetProperty("values").EnumerateObject());
            foreach (var person in people)
            {
                Assert.DoesNotContain(person, detail.Body, StringComparison.Ordinal);
            }

            var list = await _h.GetAsync(reader, "/api/wf/instances?documentType=hrm.case_decision", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            var row = list.Json.EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == instance); // S1.99: title, state and since when; no name and nothing to cancel
            Assert.True(row.GetProperty("confidential").GetBoolean());
            Assert.False(row.GetProperty("canCancel").GetBoolean());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("requesterName").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("waitingFor").ValueKind);
            foreach (var person in people)
            {
                Assert.DoesNotContain(person, list.Body, StringComparison.Ordinal);
            }
        }

        // S1.99: who asked is told to whoever asked, nobody else; the plain lists of the engine's tables, one record and an export hold nothing of a confidential request at all.
        var mine = await _h.GetAsync(r.Intake, $"/api/wf/instances/{instance}", Ct);
        Assert.True(mine.Status is HttpStatusCode.OK or HttpStatusCode.Forbidden or HttpStatusCode.NotFound, mine.Body);
        foreach (var reader in new[] { admin, auditor })
        {
            foreach (var path in new[] { $"/api/wf/instances/{instance}", "/api/wf/instances?documentType=hrm.case_decision" })
            {
                Assert.DoesNotContain(r.Intake.ToString(), (await _h.GetAsync(reader, path, Ct)).Body, StringComparison.Ordinal);
            }

            await NothingInTheTablesAsync(reader);
        }

        // Nobody outside the route cancels, reassigns or takes over the decision.
        var cancel = await _h.PostAsync(admin, $"/api/wf/instances/{instance}/cancel", new { reason = "tidy up" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, cancel.Status);
        Assert.Contains("errors.workflow.confidential", cancel.Body, StringComparison.Ordinal);
        var reassign = await _h.PostAsync(admin, $"/api/wf/tasks/{task}/reassign", new { toUserId = r.HrAdmin, reason = "workload" }, Ct);
        Assert.Contains("errors.workflow.confidential", reassign.Body, StringComparison.Ordinal);
        var handOn = await _h.PostAsync(r.Decider, $"/api/wf/tasks/{task}/reassign", new { toUserId = r.Investigator, reason = "away" }, Ct);
        Assert.Contains("errors.workflow.confidential", handOn.Body, StringComparison.Ordinal);

        // G26 (B110): nor is anybody offered for it, and the administrators' list has no button for it.
        foreach (var asker in new[] { admin, r.Decider })
        {
            var offered = await _h.GetAsync(asker, $"/api/wf/tasks/{task}/people", Ct);
            Assert.True(offered.Status == HttpStatusCode.BadRequest && offered.Body.Contains("errors.workflow.confidential", StringComparison.Ordinal), offered.Body);
        }

        var listed = (await _h.GetAsync(admin, "/api/wf/instances?documentType=hrm.case_decision", Ct)).Json.EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == instance);
        Assert.False(listed.GetProperty("canPassOn").GetBoolean());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("waitingFor").ValueKind);

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{task}/approve", new { comment = "Agreed with the witness findings" }, Ct)).Status);
        Assert.Equal("decided", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
        await NothingInTheTablesAsync(admin); // decided, with the comment of the person who decided
        var done = await _h.GetAsync(admin, $"/api/wf/instances/{instance}", Ct);
        Assert.DoesNotContain("witness findings", done.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Decider.ToString(), done.Body, StringComparison.Ordinal);

        // Review M8: the change log and the access log list no case entry to them; a designated case auditor who also reads the logs finds them (the chain keeps all).
        foreach (var path in new[] { "/api/aud/changes?entityType=hrm.cases", "/api/aud/changes?entityType=hrm.case_members", "/api/aud/access-log?entityType=hrm.cases" })
        {
            var log = await _h.GetAsync(auditor, path, Ct);
            Assert.True(log.Status == HttpStatusCode.OK, path + " " + log.Body);
            Assert.DoesNotContain(id.ToString(), log.Body, StringComparison.Ordinal);
            var adminLog = await _h.GetAsync(admin, path, Ct);
            Assert.True(adminLog.Status is HttpStatusCode.OK or HttpStatusCode.Forbidden, path + " " + adminLog.Body);
            Assert.DoesNotContain(id.ToString(), adminLog.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(auditor, $"/api/aud/history/hrm.cases/{id}", Ct)).Status);
        await _h.AssignAsync(r.Auditor, await _h.RoleIdAsync("auditor", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Contains(id.ToString(), (await _h.GetAsync(r.Auditor, "/api/aud/changes?entityType=hrm.cases", Ct)).Body, StringComparison.Ordinal);

        // Review L7: the outbox events carry ids, number and status, never the outcome code.
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type like 'hrm.case.%' and (payload ? 'outcome' or payload ? 'source')", Ct, id));
    }

    [Trait("Requirement", "FR-XM-28")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_XM_32_a_late_case_decision_stays_with_its_named_decider_and_a_delegation_never_lets_one_person_decide_both_steps()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync(secondStep: true));
        await r.MemberAsync(id, r.Decider, "decider");
        await r.MemberAsync(id, r.SecondDecider, "decider");
        var proposed = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/decision",
            new { outcome = "upheld", reasons = "Supported.", deciderUserId = r.Decider, secondDeciderUserId = r.SecondDecider }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.OK, proposed.Body);
        var instance = proposed.Json.GetProperty("workflowInstanceId").GetGuid();

        // Review M3: the first decider delegates to the second; the delegation does not reach the case, so the second cannot decide the first step.
        var today = CompanyToday;
        var delegated = await _h.PostAsync(r.Decider, "/api/iam/me/delegations", new { toUserId = r.SecondDecider, from = today, to = today.AddDays(30), reason = "leave" }, Ct);
        Assert.True(delegated.Status is HttpStatusCode.OK or HttpStatusCode.Created, delegated.Body);
        var (step1, assignee1) = await r.DecisionTaskAsync(id);
        Assert.Equal(r.Decider, assignee1);
        Assert.DoesNotContain(step1.ToString(), (await _h.GetAsync(r.SecondDecider, "/api/wf/inbox", Ct)).Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.SecondDecider, $"/api/wf/tasks/{step1}/approve", new { comment = "for them" }, Ct)).Status);

        // Review M1: past every time limit the escalation leaves the task with the named decider; nobody else holds one.
        _h.Clock.Advance(TimeSpan.FromDays(20));
        var runner = new WorkflowEscalationRunner(_h.Fixture.Options, _h.App.Services.GetRequiredService<ITenantDataSourceFactory>(),
            _h.App.Services.GetRequiredService<ILicenceResolver>(), _h.App.Services.GetRequiredService<IServiceScopeFactory>());
        var run = Assert.Single(await runner.RunAsync(_h.Code, Ct));
        Assert.True(run.Error is null && run.Skipped is null, run.Error ?? run.Skipped);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending' and assignee_user_id = $2", Ct, instance, r.Decider));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending' and assignee_user_id <> all($2)", Ct,
            instance, new[] { r.Decider, r.SecondDecider }));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Decider, $"/api/wf/tasks/{step1}/approve", new { comment = "Agreed" }, Ct)).Status);
        var (step2, assignee2) = await r.DecisionTaskAsync(id);
        Assert.Equal(r.SecondDecider, assignee2);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.SecondDecider, $"/api/wf/tasks/{step2}/approve", new { comment = "Agreed too" }, Ct)).Status);
        Assert.Equal("decided", await _h.ScalarAsync<string>("select status from hrm.cases where id = $1", Ct, id));
    }

    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "BR-14")]
    [Fact]
    public async Task FR_HRM_ERL_01_a_last_owner_who_declares_a_conflict_hands_the_case_on_and_with_nobody_to_take_it_the_declaration_is_refused()
    {
        var r = await CaseRig.CreateAsync(_h);

        // HR opens a case for another owner; that owner declares a conflict: the HR person who opened it is asked to own it.
        var opened = await _h.PostAsync(r.Intake, CaseRig.Cases, new
        {
            companyId = r.Org.Company, typeId = await r.TypeAsync(), complainantEmploymentId = r.Complainant, respondentEmploymentId = r.Respondent,
            summary = "Damage to the store room.", ownerUserId = r.Investigator,
        }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        var id = opened.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = false, reason = "Related to the respondent" }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.case_members where case_id = $1 and user_id = $2 and role = 'owner' and removed_at is null", Ct, id, r.Intake));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.Intake, id)).Status);

        // An employee's grievance whose only intake person declares a conflict: nobody else may take it, so the declaration is refused and the owner stays named.
        var type = await r.TypeAsync(employeeMayRaise: true, intake: [r.Investigator]);
        var raised = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = type, respondentEmploymentId = r.Respondent, summary = "Shouting." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
        var grievance = raised.Json.GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(r.Investigator, $"{CaseRig.Cases}/{grievance}/declaration", new { noConflict = false, reason = "Friend of the respondent" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.case.last_owner", refused.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.case_members where case_id = $1 and role = 'owner' and removed_at is null", Ct, grievance));
    }

    [Trait("Requirement", "BR-14")]
    [Trait("Requirement", "FR-HRM-ERL-03")]
    [Fact]
    public async Task BR_14_a_party_is_recognised_by_the_person_through_any_user_and_a_member_who_leaves_loses_access()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());

        // Review M4: a second user of the respondent's person (through another employment) is a party: not an auditor of the case and never a member.
        var second = await _h.UserAsync(Ct);
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.employments disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, """
                insert into hrm.employments
                select (jsonb_populate_record(null::hrm.employments, to_jsonb(e) || jsonb_build_object('id', $1::uuid, 'employee_no', e.employee_no || 'B', 'user_ref', $2::uuid, 'is_primary', false))).*
                from hrm.employments e where e.id = $3
                """, Ct, Guid.CreateVersion7(), second, r.Respondent);
            await AccessHarness.ExecAsync(owner, "alter table hrm.employments enable trigger user", Ct);
        }

        await _h.AssignAsync(second, await _h.RoleAsync(Ct, ["hrm.cases.audit"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(second, id, "routine audit")).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(second, $"{CaseRig.Cases}?asAuditor=true", Ct)).Body, StringComparison.Ordinal);
        var asMember = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/members", new { userId = second, role = "investigator" }, Ct);
        Assert.Contains("errors.hrm.case.party_member", asMember.Body, StringComparison.Ordinal);
        var forged = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("""
            insert into hrm.case_members (id, company_id, case_id, user_id, role, added_by, added_at, created_at, created_by, updated_at, updated_by)
            select $1, company_id, id, $2, 'investigator', $3, now(), now(), $3, now(), $3 from hrm.cases where id = $4
            """, Ct, Guid.CreateVersion7(), second, r.Intake, id));
        Assert.Equal("ck_case_members_party", forged.ConstraintName);

        // Review L1, L3: the designated auditor names a purpose for the team and the stage log; a team member of role auditor may verify the chain.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}/{id}/members", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}/{id}/members?purpose=annual%20audit", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(r.Auditor, $"{CaseRig.Cases}/{id}/stage-log", Ct)).Status);
        await r.MemberAsync(id, r.SecondDecider, "auditor");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.SecondDecider, $"{CaseRig.Cases}/{id}/verify", Ct)).Status);

        // Review M5: the investigator leaves the company; their membership no longer opens the case, even while their user is active.
        await r.MemberAsync(id, r.Investigator, "investigator");
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.Investigator, id)).Status);
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.employments disable trigger user", Ct);
            await AccessHarness.ExecAsync(owner, "update hrm.employments set status = 'separated' where user_ref = $1", Ct, r.Investigator);
            await AccessHarness.ExecAsync(owner, "alter table hrm.employments enable trigger user", Ct);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.Investigator, id)).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(r.Investigator, CaseRig.Cases, Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "GHR-05")]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Fact]
    public async Task GHR_05_the_privacy_planner_sees_the_cases_of_a_party_and_a_member_so_their_identity_waits_for_the_case_period()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        await r.MemberAsync(id, r.Investigator, "investigator");
        foreach (var (employment, user) in new[] { (r.Respondent, r.RespondentUser), (await EmploymentOfAsync(r.Investigator), r.Investigator) })
        {
            var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
            var subject = new PersonalDataSubject(person, [employment], [user], r.HrAdmin);
            var holdings = await InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").HoldingsAsync(subject, Ct));
            Assert.True(holdings.Single(h => h.Category == "cases").Records >= 1);
        }
    }

    private Task<Guid> EmploymentOfAsync(Guid user) => _h.ScalarAsync<Guid>("select id from hrm.employments where user_ref = $1 order by created_at limit 1", Ct, user);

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
