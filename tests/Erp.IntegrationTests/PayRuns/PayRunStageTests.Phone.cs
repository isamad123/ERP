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
                Assert.DoesNotContain("53322", answer.Body, StringComparison.Ordinal);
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
}
