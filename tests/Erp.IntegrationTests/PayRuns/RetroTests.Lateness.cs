using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Pay deducted for lateness and given back, whatever comes first: closing the attendance, the correction, the calculation or the lock (G7, B25, R-3760, R-3761, R-3817, R-3823; FR-HRM-ATT-13, FR-XM-26,
/// FR-HRM-PAY-16). TEST ONLY: one late day a calendar month is free, each other one costs 300; a day worked pays 100.
/// </summary>
public sealed partial class RetroTests
{
    private const decimal Each = 300m;
    private static readonly string[] Permanent = ["permanent"];

    private sealed record Late(Stage S, Guid Hr, Guid Approver, Guid Employment, Guid Group, DateOnly[] Days, List<(Guid Id, DateOnly Start, DateOnly End)> Periods);

    /// <summary>
    /// One person, late (25 minutes) on Monday, Tuesday and Wednesday of the first full week of the month before last; with weekly pay on Monday and Tuesday and on the Monday after. The days are punched and worked out by
    /// the real engine. The periods: that month and last month, or the two weeks and the one after them.
    /// </summary>
    private async Task<Late> LateAsync(bool weekly)
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var hr = await _h.UserAsync(Ct);
        var everyHr = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, everyHr, [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        var month = rig.Period.Start.AddMonths(-1); // last month is the one that pays what comes back
        await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = month.Month >= 7 ? month.Year : month.Year - 1 }, Ct); // there already, unless the month before last lies in the tax year before
        var monday = month;
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        var from = month.AddDays(-400);
        var group = rig.Group;
        if (weekly)
        {
            var made = await _h.PostAsync(hr, "/api/hrm/pay-groups", new { companyId = rig.Company, code = PayRunRig.Code("PG"), nameI18n = new { en = "Weekly", ur = "ہفتہ وار" }, frequency = "weekly", taxYearStartMonth = 1, cutOffDay = 0, paymentDay = 1 }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            group = made.Json.GetProperty("id").GetGuid();
            foreach (var year in new[] { monday.Year, monday.AddDays(21).Year }.Distinct())
            {
                Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"/api/hrm/pay-groups/{group}/periods/generate", new { taxYear = year, weekStartsOn = "monday" }, Ct)).Status);
            }
        }

        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var late = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "formula", formula: "$late_deductions * 300"));
        var dayPay = await rig.ComponentAsync("earning", 3, PayRunRig.Version(from, "formula", formula: "$worked_days * 100"));
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null), (late.Id, 2, null, null), (dayPay.Id, 3, null, null));
        var employment = await rig.HireAsync(month.AddDays(-40), group: group);
        await rig.PayAsync(employment, structure, month.AddDays(-40), (basic.Id, 30_000m));
        var account = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new
        {
            changes = new[] { new { action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(month.AddDays(-40)) } },
            reason = "salary account", duplicates = "review",
        }, Ct);
        Assert.True(account.Status is HttpStatusCode.OK or HttpStatusCode.Created, account.Body);

        // The rule and the days, all through the API and the real engine.
        var (policy, _) = await _h.ActivePolicyAsync(hr, rig.Company, "attendance", new
        {
            lateGraceMinutes = 10, earlyGraceMinutes = 10, absentBelowMinutes = 240, breakMode = "fixed", breakMinutes = 60, roundingMode = "none", shiftWindowMinutes = 240, weeklyOffWork = "record", holidayWork = "record",
            latePenalty = new { allowedPerMonth = 1, action = "pay_deduction" },
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(hr, rig.Company, "attendance", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        var shift = await _h.PostAsync(hr, "/api/hrm/shifts", new
        {
            companyId = rig.Company, code = PayRunRig.Code("S"), nameI18n = new { en = "Day", ur = "دن" }, shiftType = "fixed", startTime = "09:00", endTime = "18:00", crossesMidnight = false, minFullDayMinutes = 420,
        }, Ct);
        Assert.True(shift.Status == HttpStatusCode.Created, shift.Body);
        DateOnly[] days = weekly ? [monday, monday.AddDays(1), monday.AddDays(7)] : [monday, monday.AddDays(1), monday.AddDays(2)];
        var roster = await _h.PostAsync(hr, "/api/hrm/rosters", new { companyId = rig.Company, name = "Late days", orgUnitId = rig.Place.OrgUnit, periodStart = PayRunRig.Iso(days[0]), periodEnd = PayRunRig.Iso(days[2]) }, Ct);
        Assert.True(roster.Status == HttpStatusCode.Created, roster.Body);
        var id = roster.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"/api/hrm/rosters/{id}/days", new
        {
            changes = days.Select(d => new { employmentId = employment, workDate = PayRunRig.Iso(d), dayType = "working", shiftId = shift.Json.GetProperty("id").GetGuid() }).ToArray(),
        }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"/api/hrm/rosters/{id}/publish", new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.rosters where id = $1", Ct, id) }, Ct)).Status);
        foreach (var d in days)
        {
            var punched = await _h.PostAsync(hr, "/api/hrm/attendance/events", new
            {
                events = new[] { (At: "09:25", Way: "in"), (At: "18:30", Way: "out") }.Select(p => new { employmentId = employment, eventAt = $"{PayRunRig.Iso(d)}T{p.At}:00+05:00", direction = p.Way, source = "hr_entry", idempotencyKey = "t:" + Guid.NewGuid().ToString("N") }).ToArray(),
            }, Ct);
            Assert.True(punched.Status == HttpStatusCode.OK, punched.Body);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"/api/hrm/employments/{employment}/attendance-days/process", new { from = PayRunRig.Iso(days[0]), to = PayRunRig.Iso(days[2]) }, Ct)).Status);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.attendance_penalties where employment_id = $1 and action = 'pay_deduction' and status = 'applied'", employment));

        var periods = new List<(Guid, DateOnly, DateOnly)>();
        for (var on = weekly ? monday : month; periods.Count < (weekly ? 3 : 2); on = weekly ? on.AddDays(7) : on.AddMonths(1))
        {
            var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date <= $2 and end_date >= $2", Ct, group, on);
            periods.Add((period, await _h.ScalarAsync<DateOnly>("select start_date from hrm.pay_periods where id = $1", Ct, period), await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, period)));
        }

        var s = new Stage(rig, basic, late, dayPay, structure, periods);
        await GoLiveAsync(s);
        return new Late(s, hr, await _h.UserAsync(Ct, null, "hr_admin"), employment, group, days, periods);
    }

    /// <summary>The attendance of the period closed by hand, before any payroll of it exists.</summary>
    private Task CloseByHandAsync(Late l, int period) => _h.ExecAsync("""
        insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, locked_at, lock_kind, locked_by, created_at, created_by, updated_at, updated_by)
        select gen_random_uuid(), company_id, pay_group_id, id, start_date, end_date, 'locked', now(), 'manual', created_by, now(), created_by, now(), created_by from hrm.pay_periods where id = $1
        on conflict (pay_period_id) do update set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = excluded.locked_by
        """, Ct, l.Periods[period].Id);

    private async Task<Guid> RunAsync(Late l, int period)
    {
        var run = await l.S.Rig.RunAsync(l.Periods[period].Id, l.Group);
        await l.S.Rig.AskAsync(run);
        await l.S.Rig.RunJobsAsync();
        Assert.Equal("calculated", await RunStatusAsync(run));
        return run;
    }

    private async Task FinishAsync(Late l, Guid run)
    {
        await ApprovedAsync(l.S, run);
        await LockAsync(l.S, run);
    }

    /// <summary>A day corrected (<c>present</c>, <c>absent</c>, <c>late</c>) or the deduction of a day waived, asked by HR and approved by somebody else; the event is handled.</summary>
    private async Task PutRightAsync(Late l, DateOnly day, string how)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var asked = how == "waived"
            ? await _h.PostAsync(l.Hr, $"/api/hrm/attendance/penalties/{await _h.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2 and status = 'applied'", Ct, l.Employment, day)}/waiver", new { reason = "TEST flood" }, Ct)
            : await _h.PostAsync(l.Hr, "/api/hrm/attendance/adjustments", new
            {
                employmentId = l.Employment, kind = "attendance", reason = "TEST reader", days = new[] { new { date = PayRunRig.Iso(day), result = how, workedMinutes = how == "absent" ? 0 : 480, lateMinutes = how == "late" ? 25 : 0 } },
            }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await DecidedAsync(l, asked);
    }

    private async Task DecidedAsync(Late l, Answer asked)
    {
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        var approved = await _h.PostAsync(l.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var adjustment = asked.Json.GetProperty("id").GetGuid();
        await DispatchAsync(async () => await CountAsync("""
            select count(*) from hrm.outbox_messages o where o.event_type = 'hrm.attendance.adjustment_approved' and o.payload::text like '%' || $1 || '%'
              and exists (select 1 from hrm.inbox_messages i where i.message_id = o.id and i.consumer = $2)
            """, adjustment.ToString(), Hrm.Contracts.Payroll.RetroCodes.Consumer) == 1);
    }

    /// <summary>What is owed for each period: the deductions given back (a positive figure is money for the person) and the pay of days.</summary>
    private async Task<string> OwedAsync(Late l)
    {
        var rows = await RetroRowsAsync(l.Employment);
        return string.Join('|', l.Periods.Select((p, n) => (n, Late: -rows.Where(r => r.Period == p.Id && r.Component == l.S.Deduction.Id).Sum(r => r.Amount), Days: rows.Where(r => r.Period == p.Id && r.Component == l.S.DayPay.Id).Sum(r => r.Amount)))
            .Where(x => x.Late != 0m || x.Days != 0m).Select(x => $"{x.n}:{x.Late:0}/{x.Days:0}"));
    }

    private Task<decimal> DeductedAsync(Late l, Guid run) => _h.ScalarAsync<decimal>(
        "select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2 and l.period_start is null", Ct, run, l.S.Deduction.Id);

    /// <summary>
    /// The example of the review (R-3817): attendance closed by hand; three late days, one free. Payroll takes 600 as the month was closed, whatever was put right before it was calculated; what is not due
    /// comes back at the lock, once.
    /// </summary>
    [Theory]
    [InlineData("waived", "before", "0:300/0")]
    [InlineData("present", "before", "0:300/0")]
    [InlineData("absent", "before", "0:300/-100")] // no late day any more, and no day worked either
    [InlineData("waived", "between", "0:300/0")]
    [InlineData("absent", "between", "0:300/-100")]
    [InlineData("waived", "after", "0:300/0")]
    [InlineData("absent", "after", "0:300/-100")]
    [InlineData("present", "remade", "0:300/0")] // put right after a first run was calculated, which is then cancelled and made again
    public async Task G7_R_3817_FR_HRM_ATT_13_FR_HRM_PAY_16_a_deduction_put_right_comes_back_whether_that_was_before_or_after_the_calculation_or_the_lock(string how, string when, string owed)
    {
        var l = await LateAsync(weekly: false);
        await CloseByHandAsync(l, 0);
        var day = how == "waived" ? l.Days[2] : l.Days[0];
        if (when == "before")
        {
            await PutRightAsync(l, day, how);
            Assert.Equal("", await OwedAsync(l)); // no payslip yet: nothing to compare with
        }

        var run = await RunAsync(l, 0);
        if (when is "between" or "remade")
        {
            await PutRightAsync(l, day, how);
        }

        if (when == "remade")
        {
            await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'cancelled' where pay_run_id = $1", Ct, run);
            await _h.ExecAsync("update hrm.pay_runs set status = 'cancelled' where id = $1", Ct, run);
            run = await RunAsync(l, 0);
        }

        Assert.Equal(2 * Each, await DeductedAsync(l, run)); // the month as it was closed (FR-XM-26)
        await FinishAsync(l, run);
        if (when == "after")
        {
            Assert.Equal("", await OwedAsync(l));
            await PutRightAsync(l, day, how);
        }

        Assert.Equal(owed, await OwedAsync(l));

        // The next month pays it once, and nothing is owed after that.
        var next = await RunAsync(l, 1);
        await FinishAsync(l, next);
        Assert.Equal(owed, await OwedAsync(l));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and status <> 'applied'", l.Employment));
        Assert.Equal(-Each, await _h.ScalarAsync<decimal>("select sum(l.amount) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2 and l.period_start is not null", Ct, next, l.S.Deduction.Id));
    }

    /// <summary>
    /// Weekly pay (R-3822): a calendar month lies in several pay periods. Monday and Tuesday of one week and Monday of the next were late, one is free: 300 in each week. A day of the first week put right
    /// takes back the deduction of the second, whether that week's payroll is finished already or only calculated.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G7_R_3822_FR_HRM_ATT_13_with_weekly_pay_a_day_put_right_gives_back_the_deduction_of_another_week_of_the_month(bool finished)
    {
        var l = await LateAsync(weekly: true);
        var first = await RunAsync(l, 0);
        await FinishAsync(l, first);
        var second = await RunAsync(l, 1);
        Assert.Equal((Each, Each), (await DeductedAsync(l, first), await DeductedAsync(l, second)));
        if (finished)
        {
            await FinishAsync(l, second);
        }

        await PutRightAsync(l, l.Days[0], "present"); // Tuesday is now the free one
        Assert.Equal("0:300/0", await OwedAsync(l));
        await PutRightAsync(l, l.Days[1], "present"); // and now the Monday of the second week is
        Assert.Equal(finished ? "0:300/0|1:300/0" : "0:300/0", await OwedAsync(l));
        if (!finished)
        {
            await FinishAsync(l, second);
        }

        Assert.Equal("0:300/0|1:300/0", await OwedAsync(l));

        // Late after all (R-3823): what came back is due again, and only that.
        await PutRightAsync(l, l.Days[1], "late");
        Assert.Equal("0:300/0", await OwedAsync(l));
    }
}
