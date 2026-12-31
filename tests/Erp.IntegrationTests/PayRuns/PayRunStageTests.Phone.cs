using System.Net;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>S1.74d with S1.93 (R-2684, R-2690, R-2841) on the request of a pay run: who may see a total, where, and which total nobody sees there.</summary>
public sealed partial class PayRunStageTests
{
    [Fact]
    public async Task R2684_FR_HRM_MSEC_09_GHR_06_a_total_needs_the_right_and_on_a_phone_the_check_and_the_total_of_one_person_is_in_no_request()
    {
        const string Total = "110224";
        await Location.LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps
        var pair = await StageAsync();
        await EmployeeAsync(pair, 50_112m);
        await EmployeeAsync(pair, 62_112m);
        var alone = await StageAsync();
        await EmployeeAsync(alone, 54_322m);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var watcher = await ReaderAsync(["wf.workflow_instances.read"], [("*", "class:salary", "read_only")]);
        async Task<(string Task, string Page)> SentAsync(Stage s)
        {
            var run = await CalculatedAsync(s);
            Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
            Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
            return ($"/api/wf/tasks/{await PendingTaskAsync(run, approver)}", $"/api/wf/instances/{await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.pay_runs where id = $1", Ct, run)}");
        }

        var two = await SentAsync(pair);
        var one = await SentAsync(alone);
        var phone = await _h.PhoneAsync(approver, Ct);
        static string[] Names(Answer a, string property) =>
            a.Json.GetProperty("context").GetProperty(property) is { ValueKind: not System.Text.Json.JsonValueKind.Null } p
                ? [.. (property == "phoneCheck" ? p.GetProperty("fields") : p).EnumerateArray().Select(l => l.GetProperty("en").GetString()!)] : [];

        // Two people: the approver may see the total, but not on a phone before the check. It waits for the check; it is not left out.
        var before = await phone.GetAsync(two.Task);
        Assert.DoesNotContain(Total, before.Body, StringComparison.Ordinal);
        Assert.Contains("Total net pay", Names(before, "phoneCheck"));
        Assert.DoesNotContain("Total net pay", Names(before, "leftOut"));

        // One person: nobody sees the total in the request, so no check would bring it. It is left out, with the check and without, on a phone and in a browser.
        async Task AloneAsync()
        {
            foreach (var answer in new[] { await phone.GetAsync(one.Task), await _h.GetAsync(approver, one.Task, Ct) })
            {
                Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
                Assert.DoesNotContain("53322", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
                Assert.Contains("Total net pay", Names(answer, "leftOut"));
                Assert.Empty(Names(answer, "phoneCheck"));
            }
        }

        await AloneAsync();
        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, _h.Clock.UtcNow);
        await AloneAsync();
        Assert.Contains(Total, (await phone.GetAsync(two.Task)).Body, StringComparison.Ordinal);

        // The check gives nobody a right: whoever only watches requests gets no amount on a phone that has passed it, as in a browser.
        var watching = await _h.PhoneAsync(watcher, Ct);
        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, watching.Session, _h.Clock.UtcNow);
        foreach (var answer in new[] { await watching.GetAsync(two.Page), await _h.GetAsync(watcher, two.Page, Ct) })
        {
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            Assert.Contains("employee_count", answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(Total, answer.Body, StringComparison.Ordinal);
        }
    }

    /// <summary>The history of a request repeats the values of every round, so what one round leaves out and what a phone may not show yet hold for all of them.</summary>
    [Fact]
    public async Task R2697_FR_HRM_MSEC_09_GHR_06_an_earlier_round_of_a_request_shows_no_amount_that_is_left_out_now_and_none_to_a_phone_before_the_check()
    {
        const string Total = "110226";
        await Location.LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps
        var s = await StageAsync();
        await EmployeeAsync(s, 50_113m);
        var second = await EmployeeAsync(s, 62_113m);
        var run = await CalculatedAsync(s);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var reader = await ReaderAsync(["wf.workflow_instances.read", "hrm.pay_runs.read"], [("hrm.pay_runs", "total_net", "read_only")]);
        async Task SendAsync(Guid sent, Stage of)
        {
            Assert.True((await _h.PostAsync(of.Rig.Manager, $"{Runs}/{sent}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
            var review = await _h.PostAsync(of.Rig.Manager, $"{Runs}/{sent}/review", new { }, Ct);
            Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        }

        Task<Guid> RequestAsync(Guid of) => _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.pay_runs where id = $1", Ct, of);
        await SendAsync(run, s);
        var instance = await RequestAsync(run);
        var page = $"/api/wf/instances/{instance}";
        var phone = await _h.PhoneAsync(reader, Ct);
        Assert.Contains(Total, (await _h.GetAsync(reader, page, Ct)).Body, StringComparison.Ordinal);

        // The amount is gone from the request and stands only in its history: the phone is asked all the same, and what the browser sees is logged.
        await _h.ExecAsync("update wf.workflow_instances set context = context #- '{values,total_net}' where id = $1", Ct, instance);
        Task<long> LoggedAsync() => _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'context.total_net' = any(fields)", Ct, reader, instance);
        var logged = await LoggedAsync();
        var closed = await phone.GetAsync(page);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.DoesNotContain(Total, closed.Body, StringComparison.Ordinal);
        Assert.Equal(logged, await LoggedAsync());
        Assert.Contains(Total, (await _h.GetAsync(reader, page, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(logged + 1, await LoggedAsync());

        // Sent for two, returned, and sent again for one of them: the first round's total is gone for everybody, with the right and with the check.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/return", new { comment = "One of them waits" }, Ct)).Status);
        var excluded = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { second }, reason = "TEST" }, Ct);
        Assert.True(excluded.Status == HttpStatusCode.OK, excluded.Body);
        await SendAsync(run, s);
        Assert.Equal(instance, await RequestAsync(run));
        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, _h.Clock.UtcNow);
        await NowhereAsync(run, Total);

        // Sent for one person by a version that still wrote the total into the history: the same.
        var alone = await StageAsync();
        await EmployeeAsync(alone, 54_323m);
        var one = await CalculatedAsync(alone);
        await SendAsync(one, alone);
        await _h.ExecAsync("""
            insert into wf.workflow_history (id, instance_id, event, actor_id, details, created_at, created_by)
            select $2, instance_id, 'started', actor_id, jsonb_set(details, '{values,total_net}', '53323'), created_at, created_by from wf.workflow_history where instance_id = $1 and event = 'started'
            """, Ct, await RequestAsync(one), Guid.CreateVersion7());
        await NowhereAsync(one, "53323");

        async Task NowhereAsync(Guid of, string amount)
        {
            var maker = await _h.ScalarAsync<Guid>("select requester_user_id from wf.workflow_instances where id = $1", Ct, await RequestAsync(of));
            await _h.AssignAsync(maker, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct); // reads their own requests, as everybody at work does
            var admin = await _h.UserAsync(Ct, null, "tenant_admin");
            var request = $"/api/wf/instances/{await RequestAsync(of)}";
            var answers = new List<Answer> { await phone.GetAsync(request) };
            foreach (var (user, path) in new[] { (approver, $"/api/wf/tasks/{await PendingTaskAsync(of, approver)}"), (reader, request), (admin, request), (maker, request), (maker, "/api/wf/my-requests"), (admin, "/api/wf/instances") })
            {
                answers.Add(await _h.GetAsync(user, path, Ct));
            }

            Assert.All(answers, a => Assert.True(a.Status == HttpStatusCode.OK, a.Body));
            Assert.All(answers, a => Assert.DoesNotContain(amount, a.Body, StringComparison.Ordinal));
        }
    }
}
