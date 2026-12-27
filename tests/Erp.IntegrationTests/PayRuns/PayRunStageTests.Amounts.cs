using System.Net;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>S1.93 (CR-219, R-2841, R-2843): who sees the totals of a pay run in its approval request, in the review that was sent and in the run's stages.</summary>
public sealed partial class PayRunStageTests
{
    [Fact]
    public async Task S193_FR_HRM_PAY_13_GHR_06_the_totals_of_a_run_in_its_approval_request_are_for_whoever_decides_it_and_for_readers_of_the_runs_totals()
    {
        const string Total = "110222";
        var s = await StageAsync();
        await EmployeeAsync(s, 50_111m);
        await EmployeeAsync(s, 62_111m); // the fixed deduction of 1,000 each: a total net of 110,222
        var run = await CalculatedAsync(s);
        Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { comment = "TEST" }, Ct)).Status);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.pay_runs where id = $1", Ct, run);
        async Task<Answer> PageAsync(Guid user, string route)
        {
            var answer = await _h.GetAsync(user, route, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{route}: {answer.Body}");
            return answer;
        }

        // The approver decides on the amounts; whoever only watches requests sees the request without them.
        Assert.Contains(Total, (await PageAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}")).Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'context.total_net' = any(fields)", Ct, approver, instance));
        var watcher = await ReaderAsync(["wf.workflow_instances.read"], [("*", "class:salary", "read_only")]);
        var watched = await PageAsync(watcher, $"/api/wf/instances/{instance}");
        Assert.DoesNotContain(Total, watched.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("total_net", watched.Body, StringComparison.Ordinal);
        Assert.Contains("employee_count", watched.Body, StringComparison.Ordinal);

        // Whoever reads the run's totals sees them in the request, the review and the stages; a role that hides them there hides them everywhere, and the generated list never carries the stages.
        string[] rights = ["wf.workflow_instances.read", "hrm.pay_runs.read"];
        foreach (var level in new[] { "read_only", "masked", "hidden" })
        {
            var reader = await ReaderAsync(rights, [("hrm.pay_runs", "total_gross", level), ("hrm.pay_runs", "total_net", level), ("hrm.pay_runs", "total_employer", level)]);
            foreach (var route in new[] { $"/api/wf/instances/{instance}", $"{Runs}/{run}/review", $"{Runs}/{run}/summary" })
            {
                var body = (await PageAsync(reader, route)).Body;
                if (level == "read_only")
                {
                    Assert.Contains(Total, body, StringComparison.Ordinal);
                }
                else
                {
                    Assert.DoesNotContain(Total, body, StringComparison.Ordinal);
                }
            }

            var review = await PageAsync(reader, $"{Runs}/{run}/review");
            Assert.Equal(2, review.Json.GetProperty("document").GetProperty("employees").GetProperty("paid").GetInt32());
            Assert.Equal(level == "read_only", review.Json.GetProperty("document").TryGetProperty("totals", out _));
            var row = (await PageAsync(reader, $"{Runs}?companyId={s.Rig.Company}")).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == run);
            Assert.False(row.TryGetProperty("stageLog", out _));
        }
    }

    /// <summary>
    /// Every generated list of HR, asked by somebody whose role masks salaries: a value of the class is there as "****" and nothing else, in the lists and in the change log (R-2851). What a list needs a parameter
    /// for, or has no page of its own, is passed over; the salary columns that were seen are counted.
    /// </summary>
    [Fact]
    public async Task S193_R_2851_GHR_06_no_generated_list_shows_a_part_of_a_masked_amount()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_111m);
        await EmployeeAsync(s, 62_111m);
        var run = await CalculatedAsync(s);
        var reads = await _h.ScalarAsync<string[]>("select array_agg(code) from iam.permissions where code like 'hrm.%.read' or code in ('aud.history.view', 'hrm.pay.results.read', 'hrm.pay.compensation.read')", Ct);
        var masked = await ReaderAsync(reads!, [("*", "class:salary", "masked")]);
        var open = await ReaderAsync(reads!, [("*", "class:salary", "read_only")]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in Erp.Hrm.Infrastructure.Generated.HrmResourceCatalog.All.Where(r => r.Fields.DesignFields.Any(f => f.FieldClass == "salary")))
        {
            var list = "/api/hrm/" + resource.Resource["hrm.".Length..].Replace('_', '-') + "?limit=100";
            var answer = await _h.GetAsync(masked, list, Ct);
            if (answer.Status != HttpStatusCode.OK || !answer.Json.TryGetProperty("items", out var items))
            {
                continue;
            }

            foreach (var row in items.EnumerateArray())
            {
                foreach (var field in resource.Fields.DesignFields.Where(f => f.FieldClass == "salary"))
                {
                    if (row.TryGetProperty(field.JsonName, out var value) && value.ValueKind != System.Text.Json.JsonValueKind.Null)
                    {
                        Assert.True(value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString() == "****", $"{list}: {field.JsonName} is {value.GetRawText()}");
                        seen.Add(resource.Resource + "." + field.Key);
                    }
                }
            }
        }

        Assert.Superset(new HashSet<string>(["hrm.pay_results.net", "hrm.pay_result_lines.amount", "hrm.compensation_lines.amount"], StringComparer.Ordinal), seen);

        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and net = 49111", Ct, run);
        Assert.Contains("49111", (await _h.GetAsync(open, $"/api/aud/history/hrm.pay_results/{result}", Ct)).Body, StringComparison.Ordinal);
        var history = await _h.GetAsync(masked, $"/api/aud/history/hrm.pay_results/{result}", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        Assert.DoesNotContain("111", System.Text.RegularExpressions.Regex.Replace(history.Body, "[0-9a-f]{8}-[0-9a-f-]{27}", string.Empty), StringComparison.Ordinal);
        Assert.Contains("\"****\"", history.Body, StringComparison.Ordinal);
    }
}
