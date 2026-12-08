using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Journeys;

/// <summary>
/// Release 1.0 end-to-end journeys 5 and 6 (e2e plan phase 3): the self-service and manager portals chained with HR's queue and approval engine, and a performance review from
/// answers to sign-off to the employee's acknowledgement with peer anonymity held throughout. Real API, real access engine, real workflow engine, real PostgreSQL.
/// Covers FR-HRM-SSP-01..03, FR-HRM-PRF-04..09, GHR-02, GHR-09, FR-XM-32 and the tenant rule (D-02).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PeopleJourneysTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Team = "/api/hrm/team";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> TaskOfAsync(Guid instance) =>
        await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);

    [Fact]
    public async Task J5_FR_HRM_SSP_01_FR_HRM_SSP_02_FR_HRM_SSP_03_GHR_09_FR_XM_32_employee_and_manager_requests_reach_HR_and_nobody_decides_their_own()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (report, reportUser) = await o.HireAsync("employee", managerEmployment);
        var (stranger, strangerUser) = await o.HireAsync("employee");

        // 1. The employee sees only their own profile and has no team.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reportUser, "/api/hrm/me/profile", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(reportUser, $"{Team}/members", Ct)).Status);

        // 2. The employee asks to add a mobile number: it waits, the record is untouched, they cannot approve it themselves.
        var own = await _h.PostAsync(reportUser, "/api/hrm/me/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "03001234567", isPrimary = true } }, Ct);
        Assert.True(own.Status is HttpStatusCode.Accepted or HttpStatusCode.Created or HttpStatusCode.OK, own.Body);
        if (own.Json.GetProperty("status").GetString() == "submitted")
        {
            var task = await TaskOfAsync(own.Json.GetProperty("instanceId").GetGuid());
            Assert.Empty((await _h.GetAsync(reportUser, "/api/hrm/me/profile", Ct)).Json.GetProperty("contacts").EnumerateArray());
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(reportUser, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        }

        Assert.Single((await _h.GetAsync(reportUser, "/api/hrm/me/profile", Ct)).Json.GetProperty("contacts").EnumerateArray());

        // 3. The manager sees exactly their team (never the stranger), asks for a change for a team member (always waits, recorded as the manager's) and the manager never approves it.
        var ids = (await _h.GetAsync(manager, $"{Team}/members", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Equal([report], ids);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(manager, $"{Team}/{stranger}/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "03221234567" } }, Ct)).Status);
        var asked = await _h.PostAsync(manager, $"{Team}/{report}/change-requests", new { kind = "contact", proposed = new { kind = "phone", value = "04211234567" } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var behalf = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(manager, $"/api/wf/tasks/{behalf}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{behalf}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal(2, (await _h.GetAsync(reportUser, "/api/hrm/me/profile", Ct)).Json.GetProperty("contacts").GetArrayLength());

        // 4. A service request made for the team member lands in HR's queue and in the person's own list; the stranger sees neither.
        var service = await _h.PostAsync(manager, $"{Team}/{report}/service-requests", new { kind = "salary_certificate", note = "For the bank" }, Ct);
        Assert.Equal(HttpStatusCode.Created, service.Status);
        var sid = service.Json.GetProperty("id").GetString()!;
        Assert.Contains(sid, (await _h.GetAsync(hr, "/api/hrm/service-requests/queue", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(sid, (await _h.GetAsync(reportUser, "/api/hrm/me/service-requests", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(sid, (await _h.GetAsync(strangerUser, "/api/hrm/me/service-requests", Ct)).Body, StringComparison.Ordinal);

        // 5. HR's workspace is for HR; a manager and an employee have none, and the payroll workspace shows no amounts.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(hr, "/api/hrm/workspaces/hr", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(reportUser, "/api/hrm/workspaces/hr", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, "/api/hrm/workspaces/payroll", Ct)).Status);

        // 6. Another customer sees none of it (D-02).
        var other = await AccessHarness.ForTenantAsync(fx, "jn5");
        var outsider = await other.UserAsync(Ct, null, "hr_admin");
        Assert.DoesNotContain(sid, (await other.GetAsync(outsider, "/api/hrm/service-requests/queue", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task J6_FR_HRM_PRF_04_FR_HRM_PRF_06_FR_HRM_PRF_09_GHR_02_FR_XM_32_a_review_runs_from_answers_to_sign_off_and_acknowledgement_and_peers_stay_anonymous()
    {
        var rig = await Performance.ReviewRig.CreateAsync(_h, 3, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);

        // Three peers answer with different ratings and comments; the minimum respondents is three, so the combined peer result is shown.
        await rig.PeersAnswerAsync(participant, [3, 4, 5], "Peer comment");
        var signed = await rig.SignedOffAsync(participant, 4, 5);
        Assert.Equal(HttpStatusCode.OK, signed.Status);
        Assert.Equal("signed_off", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses r join hrm.review_assignments a on a.form_response_id = r.id where a.participant_id = $1 and r.status <> 'locked'", Ct, participant));

        // The employee reads the results: the score is there, no peer is named anywhere in the answer (GHR-02, anonymity rule).
        var results = await _h.GetAsync(rig.Subject.User, $"{Performance.ReviewRig.P}/participants/{participant}/results", Ct);
        Assert.True(results.Json.GetProperty("released").GetBoolean(), results.Body);
        foreach (var peer in rig.Peers)
        {
            Assert.DoesNotContain(peer.Employment.ToString(), results.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(peer.User.ToString(), results.Body, StringComparison.OrdinalIgnoreCase);
        }

        // The employee acknowledges once; nobody else can do it for them.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, $"{Performance.ReviewRig.P}/participants/{participant}/acknowledge", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Subject.User, $"{Performance.ReviewRig.P}/participants/{participant}/acknowledge", new { comment = "Thank you" }, Ct)).Status);

        // A signed-off review keeps its rating for good (FR-XM-05).
        var change = await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.review_participants set final_score = 5 where id = $1", Ct, participant));
        Assert.Contains("keeps its rating", change.Message, StringComparison.Ordinal);

        // Another customer cannot open this review (D-02).
        var other = await AccessHarness.ForTenantAsync(fx, "jn6");
        var outsider = await other.UserAsync(Ct, null, "hr_admin");
        Assert.NotEqual(HttpStatusCode.OK, (await other.GetAsync(outsider, $"{Performance.ReviewRig.P}/participants/{participant}/results", Ct)).Status);
    }
}
