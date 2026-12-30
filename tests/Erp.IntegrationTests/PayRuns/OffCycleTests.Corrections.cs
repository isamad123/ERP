using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Policies;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// A run of which nothing is left to pay (G7, B34, R-3762; FR-HRM-PAY-10, -26, FR-XM-27), and the report of overridden rules (B77, R-3766; FR-XM-32).
/// </summary>
public sealed partial class OffCycleTests
{
    /// <summary>A payslip taken back: asked by a payroll officer, approved by a payroll manager.</summary>
    private async Task<(Guid Officer, Guid Manager)> TakeBackAsync(Guid run, Guid employment, string reason)
    {
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var asked = await _h.PostAsync(officer, $"/api/hrm/pay-results/{await ResultIdAsync(run, employment)}/reverse", new { reason }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        return (officer, manager);
    }

    private Task<string> StatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    [Fact]
    public async Task G7_FR_HRM_PAY_26_FR_HRM_PAY_10_a_month_whose_last_unpaid_payslip_is_taken_back_counts_as_paid_but_closes_only_after_its_correction_run()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        var paid = await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var wrong = await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        var run = await p.LockedRunAsync();
        var marker = await MarkerAsync(p);

        // One person is paid; the other's payslip is taken back while others still wait: not paid yet. Then the last payment is made.
        await p.Rig.PayAsync(wrong, p.Structure, p.Rig.Period.Start, (p.Basic.Id, 33_000m));
        var (officer, _) = await TakeBackAsync(run, wrong, "Salary keyed wrong");
        Assert.Equal("locked", await StatusAsync(run));
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        await PayAllAsync(p, run, marker);
        Assert.Equal("paid", await StatusAsync(run));

        // The salary that was taken back still needs its correction run before the month closes.
        var early = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("paid", await StatusAsync(run));
        var created = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "correction" }, Ct);
        var correction = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(correction);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, correction);
        Assert.True((await p.BatchesAsync(correction)).Status == HttpStatusCode.OK);
        await PayAllAsync(p, correction, marker);
        foreach (var each in new[] { correction, run })
        {
            var closed = await _h.PostAsync(officer, $"{Runs}/{each}/close", null, Ct);
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        }

        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.pay_periods where id = $1", Ct, p.Rig.Period.Id));
        Assert.NotEqual(Guid.Empty, paid);
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_26_FR_HRM_PAY_09_a_run_with_everybody_taken_back_is_paid_at_once_and_one_with_a_held_salary_never_is()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var held = await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        var hold = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{run}/holds", new { employmentId = held, reason = "Inquiry" }, Ct);
        Assert.True(hold.Status is HttpStatusCode.OK or HttpStatusCode.Created, hold.Body);
        run = await p.LockedRunWithAsync(run);
        var other = await _h.ScalarAsync<Guid>("select employment_id from hrm.pay_run_employees where pay_run_id = $1 and employment_id <> $2", Ct, run, held);
        await TakeBackAsync(run, other, "Not an employee any more");
        Assert.Equal("locked", await StatusAsync(run)); // the held salary is still owed
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct)).Status);

        var q = await PaymentRig.CreateAsync(_h, fx);
        var only = await q.EmployeeAsync(30_000m, q.Offline("cash"));
        var single = await q.LockedRunAsync();
        await TakeBackAsync(single, only, "Paid by the old system");
        Assert.Equal("paid", await StatusAsync(single)); // no payment would ever have said so
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_10_a_run_with_nothing_to_pay_and_one_left_behind_before_are_finished_by_closing_them()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        await p.EmployeeAsync(0m, p.Offline("cash"));
        var run = await p.LockedRunAsync();
        Assert.Equal("locked", await StatusAsync(run));
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var closed = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.Equal("closed", await StatusAsync(run));
        Assert.Contains("\"paid\"", await _h.ScalarAsync<string>("select stage_log::text from hrm.pay_runs where id = $1", Ct, run), StringComparison.Ordinal); // the step is on record, not skipped
    }

    /// <summary>
    /// A bonus taken back for good (R-3762, R-3822): nobody is owed its month again, so no correction run is asked for. While its amount still waits the month stays open; once that is cancelled it closes.
    /// </summary>
    [Fact]
    public async Task G7_R_3822_FR_HRM_PAY_08_FR_HRM_PAY_26_a_bonus_taken_back_and_cancelled_does_not_hold_its_month_open()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        var employee = await p.EmployeeAsync(80_000m, p.Offline("cash"));
        var from = p.Rig.Period.Start.AddDays(-400);
        var bonus = await p.Rig.ComponentAsync("earning", 5, PayRunRig.Version(from, "manual"), oneTime: true);
        var (policy, _) = await _h.ActivePolicyAsync(p.Rig.Hr, p.Rig.Company, "bonus", new
        {
            bonusKind = "annual", componentCode = bonus.Code, basis = "percent_of_component", percent = 50, basisComponentCode = p.Basic.Code, runKind = "off_cycle",
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(p.Rig.Hr, p.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        var regular = await p.LockedRunAsync();
        var marker = await MarkerAsync(p);
        Assert.True((await p.BatchesAsync(regular)).Status == HttpStatusCode.OK);
        await PayAllAsync(p, regular, marker);

        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), "/api/hrm/bonus-batches", new { policyId = policy, payPeriodId = p.Rig.Period.Id, asOf = PayRunRig.Iso(p.Rig.Period.End) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Rig.Hr, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Reviewed" }, Ct)).Status);
        var run = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, p.Rig.Period.Id);
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, run);
        var (officer, _) = await TakeBackAsync(run, employee, "Bonus was a mistake");
        Assert.Equal("paid", await StatusAsync(run));

        // The amount waits again: neither the bonus run nor the month is finished.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(officer, $"{Runs}/{regular}/close", null, Ct)).Status);
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where employment_id = $1 and source_type = 'bonus' and status = 'pending'", Ct, employee);
        var cancelled = await _h.PostAsync(p.Rig.Manager, $"/api/hrm/pay-inputs/{input}/cancel", null, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        foreach (var each in new[] { run, regular })
        {
            var closed = await _h.PostAsync(officer, $"{Runs}/{each}/close", null, Ct);
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        }

        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.pay_periods where id = $1", Ct, p.Rig.Period.Id));
    }

    [Fact]
    public async Task G7_FR_XM_32_one_report_shows_every_rule_that_was_overridden_with_who_asked_who_decided_and_why_and_payroll_sees_its_own_runs()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var wrong = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var since = _h.Clock.UtcNow;
        var run = await p.LockedRunAsync();
        var runNo = await _h.ScalarAsync<string>("select run_no from hrm.pay_runs where id = $1", Ct, run);
        var employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, wrong);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var (officer, manager) = await TakeBackAsync(run, wrong, "Salary keyed wrong for G7");
        async Task<string> NameAsync(Guid user) => await _h.ScalarAsync<string>("select display_name from iam.users where id = $1", Ct, user);

        static string Line(JsonElement x) => string.Join('|', x.GetProperty("eventType").GetString(), x.GetProperty("whatKey").GetString(), string.Join(',', x.GetProperty("about").EnumerateArray().Select(a => a.GetString())),
            x.GetProperty("decidedByName").GetString(), x.GetProperty("requestedByName").GetString(), x.GetProperty("reason").GetString());
        var expected = $"hrm.pay_result.reversed|hrm.pay.exception.reversed|{runNo},{employeeNo}|{await NameAsync(manager)}|{await NameAsync(officer)}|Salary keyed wrong for G7";

        // The report of the whole customer: administrators and auditors.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var all = await ReadAsync(admin, "/api/aud/exceptions");
        Assert.Contains(expected, all.Select(Line));
        Assert.All(all, x => Assert.DoesNotContain("30000", x.GetRawText(), StringComparison.Ordinal)); // no amount

        // Payroll's own: the runs in their scope only.
        var mine = await ReadAsync(manager, "/api/hrm/pay/exceptions");
        Assert.Contains(expected, mine.Select(Line));
        Assert.Contains(mine, x => x.GetProperty("payRunId").GetGuid() == run);
        Web.WebAnswers.Same("pay-exceptions", JsonSerializer.SerializeToElement(new { items = mine.Where(x => x.GetProperty("payRunId").GetGuid() == run), next = (string?)null }), "eventType", "whatKey");
        Web.WebAnswers.Same("exceptions", JsonSerializer.SerializeToElement(new { items = all.Where(x => Line(x) == expected), next = (string?)null }), "eventType", "whatKey");
        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleAsync(Ct, ["hrm.pay_reports.read", "hrm.pay_runs.read", "hrm.employments.read"], [("*", "all")], []), await _h.CompanyAsync(Ct), p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Empty(await ReadAsync(elsewhere, "/api/hrm/pay/exceptions"));

        // Without the right to the people, the employee is not named; the decision is.
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ["hrm.pay_reports.read", "hrm.pay_runs.read"], [("*", "all")], []), null, p.Rig.Today.AddDays(-1), null, Ct);
        var unnamed = (await ReadAsync(narrow, "/api/hrm/pay/exceptions")).Single(x => x.GetProperty("payRunId").GetGuid() == run);
        Assert.Equal([runNo], unnamed.GetProperty("about").EnumerateArray().Select(a => a.GetString()!));

        // Neither page is open to who has only the other's right, nor to an employee.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(narrow, "/api/aud/exceptions", Ct)).Status);
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, "/api/aud/exceptions", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, "/api/hrm/pay/exceptions", Ct)).Status);

        // One at a time, the pages join up and nothing is shown twice.
        var ids = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await _h.GetAsync(admin, "/api/aud/exceptions?limit=1&from=" + Uri.EscapeDataString(since.ToString("O")) + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            ids.AddRange(page.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
            cursor = page.Text("next");
        }
        while (cursor is not null && ids.Count < 500);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(await _h.ScalarAsync<long>("select count(*) from aud.security_events where details->'payload'->>'kind' = 'override' and occurred_at >= $1", Ct, since), ids.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(admin, "/api/aud/exceptions?cursor=x", Ct)).Status);

        async Task<List<JsonElement>> ReadAsync(Guid user, string path)
        {
            var answer = await _h.GetAsync(user, path + "?limit=200&from=" + Uri.EscapeDataString(since.ToString("O")), Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. answer.Json.GetProperty("items").EnumerateArray()];
        }
    }
}
