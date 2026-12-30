using System.Net;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using Erp.Kernel.Contracts.Attendance;
using Erp.Kernel.Infrastructure.ControlPlane;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Settlements;

/// <summary>
/// Somebody who leaves in the middle of a month is settled the day after (gap part G24, B99, R-3859, R-3860; FR-HRM-PAY-26, FR-HRM-ATT-17, FR-XM-26, FR-XM-05, FR-XM-32), and the finance approver reads the
/// settlement they decide about (B101, R-3865). Fictional policies and figures. The clock stands on the 10th to 26th of the next month, so the month worked in is never over by itself.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MidMonthSettlementTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string S = SettlementRig.Settlements;
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => SettlementRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);
        On(new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(9));
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset(); // other tests share the harness
        return ValueTask.CompletedTask;
    }

    /// <summary>Noon of the day in Karachi.</summary>
    private void On(DateOnly day) => _h.Clock.Advance(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);

    private Task<Guid> RunOfAsync(Guid settlement) => _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, settlement);

    private static Task<bool> LockedAsync(SettlementRig r, Guid employment, DateOnly day) =>
        r.InCustomerScopeAsync(sp => sp.GetRequiredService<IAttendancePeriodLock>().IsLockedAsync(employment, day, Ct));

    /// <summary>The days written of an employment, by result; the engine is asked to work the span out again.</summary>
    private async Task<long> WorkOutAsync(SettlementRig r, Guid employment, DateOnly from, DateOnly to)
    {
        await r.O.ProcessAsync(employment, from, to);
        return await _h.ScalarAsync<long>("select count(*) from hrm.attendance_days where employment_id = $1 and work_date between $2 and $3", Ct, employment, from, to);
    }

    private async Task<SettlementRig> RigAsync()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var from = r.Today.AddDays(-120);
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "attendance", ReportOrg.PolicyParameters, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "attendance", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        return r;
    }

    private static async Task PresentAsync(SettlementRig r, Guid employment, Guid shift, DateOnly from, DateOnly to)
    {
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToArray();
        await r.O.RosterAsync(employment, shift, days);
        await r.O.PunchAsync(employment, [.. days.SelectMany(d => new[] { (ReportOrg.At(d, "09:00"), "in"), (ReportOrg.At(d, "17:00"), "out") })]);
    }

    [Fact]
    public async Task G24_FR_HRM_PAY_26_FR_XM_26_FR_HRM_ATT_17_a_leaver_is_settled_the_day_after_the_last_day_and_only_the_leavers_days_up_to_it_are_closed_for_good()
    {
        var r = await RigAsync();
        var month = new DateOnly(r.Today.Year, r.Today.Month, 1);
        var (last, monthEnd) = (month.AddDays(8), month.AddMonths(1).AddDays(-1));
        var (leaver, _) = await r.HireAsync(month.AddYears(-3), 60_000m);
        var (stays, _) = await r.HireAsync(month.AddYears(-2), 40_000m);
        var shift = await r.O.ShiftAsync("09:00", "17:00");
        await PresentAsync(r, leaver, shift, month, last.AddDays(-1));
        await PresentAsync(r, stays, shift, month, last);
        await r.RunJobsAsync();
        await PresentAsync(r, leaver, shift, last, last); // the last day is not worked out yet, and the day before it waits to be worked out again beside it (R-3811)

        // On the last working day itself, and before the exit has taken effect, there is no settlement: the run would pay the whole month.
        On(last);
        var separation = await r.SeparationAsync(leaver, "resignation", month.AddDays(-60), 30, last, completed: false);
        var id = await r.OpenAsync(separation);
        var run = await RunOfAsync(id);
        var early = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = true }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.run.before_last_day", Iso(last)), (early.Status, early.Text("title"), early.Text("lastWorkingDay")));
        On(last.AddDays(1));
        Assert.Equal("errors.hrm.pay.run.before_last_day", (await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = true }, Ct)).Text("title"));
        await _h.ExecAsync("update hrm.employments set separation_date = $1 where id = $2", Ct, last, leaver);
        await _h.ExecAsync("update hrm.separations set status = 'completed', completed_at = now() where id = $1", Ct, separation);

        // The day after: what is unfinished of this person is asked about, two days, and nothing of the colleague; refused, nothing is closed.
        var open = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = false }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.attendance.lock.open_items"), (open.Status, open.Text("title")));
        Assert.Equal((2, 0, 0), (open.Json.GetProperty("lock").GetProperty("unprocessedDays").GetInt32(), open.Json.GetProperty("lock").GetProperty("openExceptions").GetInt32(), open.Json.GetProperty("lock").GetProperty("waitingRequests").GetInt32()));
        Assert.False(await LockedAsync(r, leaver, month));
        await r.RunJobsAsync();
        await r.CalculateAsync(id);
        var asked = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = false }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(Iso(last), asked.Json.GetProperty("lock").GetProperty("personThrough").GetString());

        // Closed: the leaver's days up to the last one, for the engine and for every login of the database; the colleague's month goes on.
        Assert.True(await LockedAsync(r, leaver, month));
        Assert.True(await LockedAsync(r, leaver, last));
        Assert.False(await LockedAsync(r, leaver, last.AddDays(1)));
        Assert.False(await LockedAsync(r, stays, month));
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.attendance_periods where pay_group_id = $1 and period_start = $2", Ct, r.O.PayGroup, month));
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
            foreach (var sql in new[]
            {
                "update hrm.attendance_days set superseded_at = now() where employment_id = $1 and work_date = $2",
                "update hrm.pay_run_employees set attendance_closed_through = null, attendance_closed_at = null where employment_id = $1 and attendance_closed_through = $2",
                "update hrm.pay_run_employees set attendance_closed_through = attendance_closed_through - 1 where employment_id = $1 and attendance_closed_through = $2",
            })
            {
                var refused = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, leaver, last));
                Assert.Equal("ck_attendance_period_locked", refused.ConstraintName);
            }
        }

        var before = await WorkOutAsync(r, leaver, month, last);
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await r.O.PunchAsync(leaver, (ReportOrg.At(last, "19:30"), "out")); // a phone sends it late: kept, and never worked out
        Assert.Equal(before, await WorkOutAsync(r, leaver, month, last));
        await r.O.PunchAsync(stays, (ReportOrg.At(last, "19:30"), "out"));
        Assert.True(await WorkOutAsync(r, stays, month, last) > 9);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, month);
        var late = await _h.GetAsync(r.Hr, $"/api/hrm/attendance/periods/{period}/late-events", Ct);
        Assert.Equal([leaver], late.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("employmentId").GetGuid()));

        // By hand (TEST ONLY): 9 days of the month's 60,000; notice was given in full.
        await r.RunJobsAsync();
        var days = monthEnd.Day;
        var net = decimal.Round(60_000m * 9m / days, 4, MidpointRounding.AwayFromZero);
        var ready = await r.DetailAsync(id);
        Assert.Equal((net, Iso(last)), (ready.GetProperty("result").GetProperty("net").GetDecimal(), ready.GetProperty("attendanceClosedThrough").GetString()));

        // Sent, approved, locked and paid within the month.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.True((await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, r.Hr, null, Ct))).Changed);

        // The month of the others, on its closing day: the leaver is neither asked about nor paid again.
        On(month.AddDays(25));
        var regular = await _h.PostAsync(r.Hr, "/api/hrm/pay-runs", new { payGroupId = r.O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(regular.Status == HttpStatusCode.Created, regular.Body);
        var regularRun = regular.Json.GetProperty("id").GetGuid();
        var rest = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{regularRun}/calculate", new { acceptOpenItems = false }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, monthEnd.Day - 9), (rest.Status, rest.Json.GetProperty("lock").GetProperty("unprocessedDays").GetInt32())); // the colleague's days since then
        await r.CalculateRunAsync(regularRun);
        Assert.Equal([stays], await _h.ScalarAsync<Guid[]>("select array_agg(employment_id) from hrm.pay_run_employees where pay_run_id = $1", Ct, regularRun));
        Assert.True(await LockedAsync(r, stays, month));

        // An error in the month of the others is still corrected: their attendance opens again although somebody was settled; the leaver's days stay as the settlement read them (FR-XM-05).
        var reopened = await r.ReopenAsync(period, regularRun);
        Assert.Equal(PeriodLockOutcome.Reopened, reopened.Outcome);
        Assert.False(await LockedAsync(r, stays, month));
        Assert.True(await LockedAsync(r, leaver, last));
        Assert.Equal(before, await WorkOutAsync(r, leaver, month, last));
        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.Equal("ck_attendance_period_locked", (await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(owner, "delete from hrm.pay_run_employees where pay_run_id = $1", Ct, run))).ConstraintName);
    }

    [Fact]
    public async Task G24_FR_XM_32_FR_XM_26_FR_XM_06_closed_attendance_opens_again_only_with_the_cancelled_run_and_by_a_checker_and_finance_only_reads()
    {
        var r = await RigAsync();
        var month = new DateOnly(r.Today.Year, r.Today.Month, 1);
        var last = month.AddDays(8);
        var (leaver, _) = await r.HireAsync(month.AddYears(-3), 60_000m);
        var shift = await r.O.ShiftAsync("09:00", "17:00");
        await PresentAsync(r, leaver, shift, month, last);
        await r.O.ProcessAsync(leaver, month, last);
        var separation = await r.SeparationAsync(leaver, "resignation", month.AddDays(-60), 30, last, completed: true);
        var id = await r.OpenAsync(separation);
        var run = await RunOfAsync(id);
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(run);

        // The finance approver, who decides about it, opens the page of the request: reading, with the amounts of the salary class, and nothing more (B101).
        var finance = await _h.UserAsync(Ct, null, "finance_approver");
        var menu = await _h.GetAsync(finance, "/api/kernel/menu", Ct);
        Assert.Contains(menu.Json.GetProperty("screens").EnumerateArray(), x => x.GetProperty("id").GetString() == "settlements" && x.GetProperty("permission").GetString() == SettlementPermissions.Read);
        var read = await _h.GetAsync(finance, $"{S}/{id}", Ct);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.True(read.Json.GetProperty("amountsShown").GetBoolean());
        Assert.False(read.Json.GetProperty("canOpenAttendance").GetBoolean());
        WebAnswers.Same("settlement-finance", read.Json, "status", "kind", "amountsShown", "canOpenAttendance");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(finance, S, Ct)).Status);
        foreach (var step in new[] { "calculate", "submit", "documents" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(finance, $"{S}/{id}/{step}", new { }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(finance, $"{S}/{id}/cancel", new { reason = "TEST", openAttendance = true }, Ct)).Status);

        // The maker may cancel the settlement (the run stays and with it the closing), but not open the attendance.
        var maker = await _h.PostAsync(r.Maker, $"{S}/{id}/cancel", new { reason = "TEST wrong day", openAttendance = true }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.settlement.open_needs_checker"), (maker.Status, maker.Text("title")));
        Assert.True((await r.DetailAsync(id, r.Approver)).GetProperty("canOpenAttendance").GetBoolean());
        Assert.False((await r.DetailAsync(id)).GetProperty("canOpenAttendance").GetBoolean());

        // Nor does whoever calculated the run, or somebody who made the settlement and may approve others (R-3860); another payroll manager does.
        await _h.AssignAsync(r.Maker, await _h.RoleIdAsync("payroll_manager", Ct), null, r.Today.AddDays(-1), null, Ct);
        foreach (var person in new[] { r.Maker, r.Hr })
        {
            Assert.False((await r.DetailAsync(id, person)).GetProperty("canOpenAttendance").GetBoolean());
            var worked = await _h.PostAsync(person, $"{S}/{id}/cancel", new { reason = "TEST", openAttendance = true }, Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.settlement.open_needs_checker"), (worked.Status, worked.Text("title")));
        }

        Assert.Equal("calculated", (await r.DetailAsync(id)).GetProperty("status").GetString());
        await r.O.PunchAsync(leaver, (ReportOrg.At(last, "19:30"), "out"));
        var before = await WorkOutAsync(r, leaver, month, last);

        var opened = await _h.PostAsync(r.Approver, $"{S}/{id}/cancel", new { reason = "TEST a punch was missing", openAttendance = true }, Ct);
        Assert.True(opened.Status == HttpStatusCode.OK && opened.Json.GetProperty("runCancelled").GetBoolean(), opened.Body);
        Assert.Equal("cancelled|0", await _h.ScalarAsync<string>("select r.status || '|' || (select count(*) from hrm.pay_results x where x.pay_run_id = r.id) from hrm.pay_runs r where r.id = $1", Ct, run));
        Assert.False(await LockedAsync(r, leaver, last));
        await r.RunJobsAsync(); // the days are worked out again by themselves, with the punch that came late
        Assert.Equal(before + 1, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_days where employment_id = $1 and work_date between $2 and $3", Ct, leaver, month, last));

        // Made again: a new run with a new number, and the days are closed again.
        var again = await r.OpenAsync(separation);
        var secondRun = await RunOfAsync(again);
        Assert.NotEqual(run, secondRun);
        await r.CalculateAsync(again);
        await r.CalculateRunAsync(secondRun);
        Assert.True(await LockedAsync(r, leaver, last));

        // While the run waits for its own approval, or is final, nothing opens.
        await _h.ExecAsync("update hrm.pay_runs set status = 'in_review' where id = $1", Ct, secondRun);
        var refused = await _h.PostAsync(r.Approver, $"{S}/{again}/cancel", new { reason = "TEST", openAttendance = true }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.settlement.run_not_cancellable"), (refused.Status, refused.Text("title")));
        Assert.Equal("calculated", (await r.DetailAsync(again)).GetProperty("status").GetString());
    }

    private const string Adjustments = "/api/hrm/attendance/adjustments";

    private Task<Answer> AskCorrectionAsync(SettlementRig r, Guid employment, DateOnly day) => _h.PostAsync(r.Hr, Adjustments, new
    {
        employmentId = employment, kind = "attendance", reason = "TEST the device lost a punch", days = new[] { new { date = Iso(day), result = "present", workedMinutes = 480, lateMinutes = 0 } },
    }, Ct);

    [Fact]
    public async Task G24_R3910_R3911_FR_XM_26_FR_XM_32_a_closed_day_is_corrected_while_the_others_month_is_open_and_then_or_with_the_month_locked_nothing_opens()
    {
        var r = await RigAsync();
        var month = new DateOnly(r.Today.Year, r.Today.Month, 1);
        var last = month.AddDays(8);
        var (leaver, _) = await r.HireAsync(month.AddYears(-3), 60_000m);
        var (stays, _) = await r.HireAsync(month.AddYears(-2), 40_000m);
        var shift = await r.O.ShiftAsync("09:00", "17:00");
        await PresentAsync(r, leaver, shift, month, last.AddDays(-2));
        await PresentAsync(r, stays, shift, month, last);
        await r.RunJobsAsync();
        await PresentAsync(r, leaver, shift, last.AddDays(-1), last); // two days stay unfinished and are accepted with the settlement
        var separation = await r.SeparationAsync(leaver, "resignation", month.AddDays(-60), 30, last, completed: true);
        var id = await r.OpenAsync(separation);
        var run = await RunOfAsync(id);
        await r.CalculateAsync(id);

        // A calculation finds the days closed or does nothing (the closing taken away behind it, the rules off for that): nobody is paid from days that still move.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = true }, Ct)).Status);
        async Task ClosingAsync(DateOnly? through)
        {
            await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = TenantLogins.DatabaseName(_h.Code) }.ConnectionString);
            await admin.OpenAsync(Ct);
            await AccessHarness.ExecAsync(admin, "set session_replication_role = replica", Ct);
            await AccessHarness.ExecAsync(admin, "update hrm.pay_run_employees set attendance_closed_through = $2 where pay_run_id = $1", Ct, run, through);
        }

        async Task CalculationAsync()
        {
            await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        await ClosingAsync(null);
        await CalculationAsync();
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from job.runs where to_jsonb(runs)::text like '%pay.job.not_locked%'", Ct) > 0);
        await ClosingAsync(last);
        _h.Clock.Advance(TimeSpan.FromMinutes(30)); // the job tries again by itself
        await CalculationAsync();
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));

        // While somebody waits for an answer about a correction the days stay closed; turned down, they may open.
        var checker = await _h.UserAsync(Ct, null, "hr_admin");
        var asked = await AskCorrectionAsync(r, leaver, month.AddDays(3));
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        async Task<Answer> OpenAgainAsync(Guid settlement) => await _h.PostAsync(r.Approver, $"{S}/{settlement}/cancel", new { reason = "TEST", openAttendance = true }, Ct);
        var waits = await OpenAgainAsync(id);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.settlement.attendance_corrections_open"), (waits.Status, waits.Text("title")));
        Assert.Equal(("calculated", "calculated"), ((await r.DetailAsync(id)).GetProperty("status").GetString(), await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run)));
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.attendance_adjustment", asked.Json.GetProperty("id").GetGuid(), checker, "reject")).Status);
        var opened = await OpenAgainAsync(id);
        Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        Assert.False(await LockedAsync(r, leaver, last));

        // Settled again with the two days accepted; now the correction is approved while the month of the others is open, and the days stay closed for good.
        var again = await r.OpenAsync(separation);
        var secondRun = await RunOfAsync(again);
        await r.CalculateAsync(again);
        await r.CalculateRunAsync(secondRun);
        var second = await AskCorrectionAsync(r, leaver, month.AddDays(3));
        Assert.True(second.Status == HttpStatusCode.Accepted, second.Body);
        var agreed = await r.DecideAsync("hrm.attendance_adjustment", second.Json.GetProperty("id").GetGuid(), checker);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        Assert.Equal("approved|open", await _h.ScalarAsync<string>("select a.status || '|' || p.status from hrm.attendance_adjustments a join hrm.attendance_periods p on p.id = a.period_id where a.id = $1", Ct, second.Json.GetProperty("id").GetGuid()));
        Assert.Equal("errors.hrm.settlement.attendance_corrections_open", (await OpenAgainAsync(again)).Text("title"));
        Assert.True(await LockedAsync(r, leaver, last));

        // The others' month: the two accepted days are not asked about again, only what the colleague's month still lacks.
        On(month.AddDays(25));
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, month);
        var regular = await _h.PostAsync(r.Hr, "/api/hrm/pay-runs", new { payGroupId = r.O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(regular.Status == HttpStatusCode.Created, regular.Body);
        var regularRun = regular.Json.GetProperty("id").GetGuid();
        var rest = await _h.PostAsync(r.Hr, $"/api/hrm/pay-runs/{regularRun}/calculate", new { acceptOpenItems = false }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, month.AddMonths(1).AddDays(-1).Day - 9), (rest.Status, rest.Json.GetProperty("lock").GetProperty("unprocessedDays").GetInt32()));
        await r.CalculateRunAsync(regularRun);

        // With the whole month locked the page does not offer it, and asked for all the same it says why, before anything is cancelled.
        Assert.False((await r.DetailAsync(again, r.Approver)).GetProperty("canOpenAttendance").GetBoolean());
        var locked = await OpenAgainAsync(again);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.settlement.attendance_month_locked"), (locked.Status, locked.Text("title")));
        Assert.Equal(("calculated", "calculated"), ((await r.DetailAsync(again)).GetProperty("status").GetString(), await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, secondRun)));
        Assert.Equal([stays], await _h.ScalarAsync<Guid[]>("select array_agg(employment_id) from hrm.pay_run_employees where pay_run_id = $1", Ct, regularRun));
    }
}
