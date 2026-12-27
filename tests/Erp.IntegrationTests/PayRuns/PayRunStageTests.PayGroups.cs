using System.Net;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// A pay group is never changed for days another group's payroll covers (slice S1.87b, R-2632; FR-HRM-PAY-01, FR-HRM-EMP-12): one person and many at once, when it is asked, when it is applied and when it is approved;
/// and a month another group paid is not named as unpaid (R-2634). Real calculations of two pay groups.
/// </summary>
public sealed partial class PayRunStageTests
{
    private const string PaidElsewhere = "errors.hrm.pay.group_paid_elsewhere";
    private const string BulkUpdates = "/api/hrm/bulk-updates";
    private static readonly string[] Waits = ["transfer"];

    /// <summary>A second pay group of the company with its periods, and its period that starts on the day.</summary>
    private async Task<(Guid Id, Guid Period)> OtherGroupAsync(Stage s, DateOnly start)
    {
        var made = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay-groups", new { companyId = s.Rig.Company, code = PayRunRig.Code("PB"), nameI18n = new { en = "Other group" }, frequency = "monthly", taxYearStartMonth = 7 }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var taxYear = start.Month >= 7 ? start.Year : start.Year - 1;
        foreach (var year in new[] { taxYear, taxYear + 1 })
        {
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(s.Rig.Manager, $"/api/hrm/pay-groups/{id}/periods/generate", new { taxYear = year }, Ct)).Status);
        }

        return (id, await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, id, start));
    }

    private async Task CloseAsync(Guid run)
    {
        await LockAsync(run, 30);
        foreach (var status in new[] { "paid", "posted", "closed" }) // a locked run only moves forward
        {
            await _h.ExecAsync("update hrm.pay_runs set status = $2, stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', $2, 'at', now())) where id = $1", Ct, run, status);
            await _h.ExecAsync("update hrm.pay_run_employees set run_status = $2 where pay_run_id = $1 and status <> 'excluded'", Ct, run, status);
        }
    }

    private async Task<Answer> ChangeAsync(Stage s, Guid employment, DateOnly from, object assignment, Guid? corrects = null) => await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/events", new
    {
        kind = corrects is null ? "transfer" : "data_correction", reasonCode = corrects is null ? "business_need" : "entry_error", effectiveDate = PayRunRig.Iso(from), assignment, correctsEventId = corrects,
        rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
    }, Ct);

    private Task<Answer> BulkAsync(Stage s, Guid group, DateOnly from, params Guid[] people) => _h.PostAsync(s.Rig.Hr, BulkUpdates, new
    {
        companyId = s.Rig.Company, field = "payGroupId", value = group.ToString(), kind = "transfer", reasonCode = "business_need", effectiveDate = PayRunRig.Iso(from), selection = new { mode = "list", ids = people },
    }, Ct);

    private async Task ApproveTaskAsync(Guid approver, Answer sent, HttpStatusCode expected = HttpStatusCode.OK, string? error = null)
    {
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, sent.Json.GetProperty("instanceId").GetGuid());
        var decided = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(decided.Status == expected, decided.Body);
        if (error is not null)
        {
            Assert.Equal(error, decided.Text("title"));
        }
    }

    private static void AssertPaidElsewhere(Answer refused, DateOnly possible)
    {
        Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
        Assert.Equal((PaidElsewhere, PayRunRig.Iso(possible)), (refused.Json.GetProperty("errors").GetProperty("assignment.payGroupId")[0].GetString(), refused.Json.GetProperty("possibleFrom").GetString()));
    }

    [Fact]
    public async Task S187b_R_2632_FR_HRM_PAY_01_FR_HRM_EMP_12_nobody_moves_to_another_pay_group_for_days_their_group_has_paid_and_the_refusal_names_the_first_possible_day()
    {
        var s = await StageAsync();
        var (firstPeriod, month) = await PeriodAsync(s, 2);
        var next = month.AddMonths(1);
        var (other, otherPeriod) = await OtherGroupAsync(s, month);
        var (one, two) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        var own = await EmployeeAsync(s, 40_000m, group: other);
        var draftedBefore = await BulkAsync(s, other, month, two);
        Assert.Equal(1, draftedBefore.Json.GetProperty("planned").GetInt32()); // nothing is paid yet
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var early = draftedBefore.Json.GetProperty("id").GetGuid();
        await ApproveTaskAsync(approver, await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{early}/submit", new { }, Ct));

        // The month is paid by the first group and closed.
        await CloseAsync(await CalculatedAsync(s, firstPeriod));

        // One person: refused from the first and from the middle of the paid month, by a new change and by a correction of the hire; the first possible day is the one after it. A change of anything else is not stopped.
        AssertPaidElsewhere(await ChangeAsync(s, one, month, new { payGroupId = other }), next);
        AssertPaidElsewhere(await ChangeAsync(s, one, month.AddDays(14), new { payGroupId = other }), next);
        var hire = await _h.ScalarAsync<Guid>("select id from hrm.employment_events where employment_id = $1 and kind = 'hire'", Ct, one);
        AssertPaidElsewhere(await ChangeAsync(s, one, await _h.ScalarAsync<DateOnly>("select effective_date from hrm.employment_events where id = $1", Ct, hire), new { payGroupId = other }, hire), next);
        var title = await ChangeAsync(s, one, month.AddDays(9), new { title = "Senior officer" });
        Assert.True(title.Status == HttpStatusCode.Created, title.Body);

        // Many: named in the preview with the day, before anybody approves; and when it was approved before the month was paid, when it is applied.
        var refused = await BulkAsync(s, other, month, one, two);
        Assert.Equal((0, 2), (refused.Json.GetProperty("planned").GetInt32(), refused.Json.GetProperty("blocked").GetInt32()));
        Assert.All(refused.Json.GetProperty("blockedItems").EnumerateArray(), i => Assert.Equal((PaidElsewhere, PayRunRig.Iso(next)), (i.GetProperty("message").GetString(), i.GetProperty("possibleFrom").GetString())));
        var applied = await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{early}/apply", new { }, Ct);
        Assert.Equal((0, 1), (applied.Json.GetProperty("applied").GetInt32(), applied.Json.GetProperty("failed").GetInt32()));
        Assert.Equal($"{PaidElsewhere}|{PayRunRig.Iso(next)}", await _h.ScalarAsync<string>("select message || '|' || possible_from from hrm.bulk_update_items where bulk_update_id = $1", Ct, early));

        // From the first possible day both move, and the other group's payroll of both months works for everybody in it.
        var moved = await BulkAsync(s, other, next, one, two);
        Assert.Equal(2, moved.Json.GetProperty("planned").GetInt32());
        var id = moved.Json.GetProperty("id").GetGuid();
        await ApproveTaskAsync(approver, await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/submit", new { }, Ct));
        Assert.Equal(2, (await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/apply", new { }, Ct)).Json.GetProperty("applied").GetInt32());
        Task<Guid[]> InAsync(Guid run) => _h.ScalarAsync<Guid[]>("select array_agg(employment_id order by employment_id) from hrm.pay_run_employees where pay_run_id = $1 and status <> 'excluded'", Ct, run);
        var paid = await CalculatedAsync(s, otherPeriod, other);
        Assert.Equal([own], await InAsync(paid));
        await CloseAsync(paid);
        var both = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, other, next);
        Assert.Equal(new[] { own, one, two }.Order(), (await InAsync(await CalculatedAsync(s, both, other))).Order());
    }

    /// <summary>S1.92: a way back from a day the new group's payroll covers could never be finished; it is refused when it is asked for and when it is approved, with the first possible day.</summary>
    [Fact]
    public async Task S192_R_2635_FR_HRM_PAY_01_FR_HRM_EMP_12_a_way_back_from_a_paid_day_is_refused_before_anybody_approves_and_the_approved_day_is_the_one_that_counts()
    {
        var s = await StageAsync();
        var (_, month) = await PeriodAsync(s, 2);
        var next = month.AddMonths(1);
        var (other, otherPeriod) = await OtherGroupAsync(s, month);
        var (one, two) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var id = (await BulkAsync(s, other, month, one, two)).Json.GetProperty("id").GetGuid();
        await ApproveTaskAsync(approver, await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/submit", new { }, Ct));
        Assert.Equal(2, (await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/apply", new { }, Ct)).Json.GetProperty("applied").GetInt32());
        Task<Answer> Back(DateOnly day) => _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/rollback", new { reasonCode = "business_need", effectiveDate = PayRunRig.Iso(day) }, Ct);

        // Asked before the new group paid the month, decided after it: refused, and rejecting it leaves the change as it was.
        var early = await Back(month);
        await CloseAsync(await CalculatedAsync(s, otherPeriod, other));
        await ApproveTaskAsync(approver, early, HttpStatusCode.BadRequest, PaidElsewhere);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, early.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/reject", new { comment = "the month is paid" }, Ct)).Status);
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.bulk_updates where id = $1", Ct, id));

        // Asked now: refused at once with the first possible day; nothing waits for anybody.
        var refused = await Back(month);
        Assert.Equal((HttpStatusCode.Conflict, PaidElsewhere, PayRunRig.Iso(next)), (refused.Status, refused.Text("title"), refused.Json.GetProperty("possibleFrom").GetString()));
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.bulk_updates where id = $1", Ct, id));

        // From that day it goes through; another day sent with the call is answered in words, and the approved one counts.
        await ApproveTaskAsync(approver, await Back(next));
        var changed = await Back(next.AddDays(4));
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.bulk.rollback_day_fixed", PayRunRig.Iso(next)), (changed.Status, changed.Text("title"), changed.Json.GetProperty("effectiveDate").GetString()));
        var rolled = await _h.PostAsync(s.Rig.Hr, $"{BulkUpdates}/{id}/rollback", new { }, Ct);
        Assert.Equal(("rolled_back", 2), (rolled.Text("status"), rolled.Json.GetProperty("rolledBack").GetInt32()));
        foreach (var e in new[] { one, two })
        {
            Assert.Equal(s.Rig.Group, await _h.ScalarAsync<Guid>("select pay_group_id from hrm.employment_assignments where employment_id = $1 and valid_from = $2 and valid_to is null", Ct, e, next));
        }
    }

    [Fact]
    public async Task S187b_R_2632_FR_HRM_PAY_01_FR_XM_32_a_change_that_waited_for_approval_is_asked_again_when_it_is_approved()
    {
        var s = await StageAsync();
        var (firstPeriod, month) = await PeriodAsync(s, 2);
        var (other, _) = await OtherGroupAsync(s, month);
        var person = await EmployeeAsync(s, 50_000m);
        await s.Rig.SettingAsync("hrm.employment_events.approval_kinds", Waits);
        var approver = await _h.UserAsync(Ct, null, "hr_admin"); // before the request: the task goes to who holds the role then
        var waiting = await ChangeAsync(s, person, month, new { payGroupId = other });
        await CloseAsync(await CalculatedAsync(s, firstPeriod));
        await ApproveTaskAsync(approver, waiting, HttpStatusCode.BadRequest, PaidElsewhere);
        Assert.Equal(s.Rig.Group, await _h.ScalarAsync<Guid>("select pay_group_id from hrm.employment_assignments where employment_id = $1 and valid_to is null", Ct, person));
    }

    [Fact]
    public async Task S187b_R_2634_FR_HRM_PAY_11_a_month_another_pay_group_paid_is_not_named_as_unpaid_but_the_days_it_did_not_pay_are()
    {
        var s = await StageAsync();
        var (firstPeriod, month) = await PeriodAsync(s, 2);
        var next = month.AddMonths(1);
        var (other, otherPeriod) = await OtherGroupAsync(s, month);
        var (whole, half) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        await EmployeeAsync(s, 40_000m, group: other);

        // Recorded before R-2632: both moved to the other group from days of a month that group locked without them. One was paid for the whole month by the first group, the other for its first half only.
        async Task MovedAsync(Guid e, DateOnly from)
        {
            await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2 where employment_id = $1 and valid_to is null", Ct, e, from);
            await _h.ExecAsync("insert into hrm.employment_assignments select (jsonb_populate_record(a, jsonb_build_object('id', gen_random_uuid(), 'valid_from', $2::date, 'valid_to', null, 'pay_group_id', $3::uuid))).* from hrm.employment_assignments a where employment_id = $1", Ct, e, from, other);
        }

        await CloseAsync(await CalculatedAsync(s, otherPeriod, other));
        await MovedAsync(half, month.AddDays(14));
        await CloseAsync(await CalculatedAsync(s, firstPeriod));
        await MovedAsync(whole, month);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, other, next);
        Assert.Equal([(half, $"{PayRunRig.Iso(month)}/{PayRunRig.Iso(next.AddDays(-1))}")], await NamedAsync(s, await CalculatedAsync(s, period, other)));
    }
}
