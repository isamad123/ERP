using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Early salary release (slice S1.82a; CR-201, R-2096 to R-2108; FR-HRM-PAY-09, -10, -13, -15, -28, -30, -33; FR-XM-05, -26, -27, -29, -32) through the real API pipeline, the real job worker, the real
/// approval route and a real PostgreSQL. Every amount is worked out by hand in the comments. <b>Every tax and policy number is FICTIONAL and for tests only</b> (AS-4). Dates are the harness clock's:
/// each test starts on the 15th of a month (an early run is made inside the month it pays, R-2173) and moves the clock on to the month end.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("ChangeRequest", "CR-201")]
[Trait("Requirement", "FR-HRM-PAY-15")]
public sealed partial class EarlySalaryTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] Logins = [TenantLogins.Owner, TenantLogins.ReadWrite];
    private static readonly string[] MovesWait = ["transfer"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);
        On(new DateOnly(today.Year, today.Month, 15).AddMonths(-2));
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset(); // other tests share the harness
        return ValueTask.CompletedTask;
    }

    /// <summary>Moves the harness clock to an hour of a day in Karachi (the companies' time zone).</summary>
    private void On(DateOnly day, int hour = 12) => _h.Clock.Advance(new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);

    /// <summary>The 3rd of the month after the period: the month is over.</summary>
    private void AfterMonth((Guid Id, DateOnly Start, DateOnly End) period) => On(period.End.AddDays(3));

    // ------------------------------------------------------------------ the whole path: 100% early, unpaid days after it, the rest carried and taken back under the cap

    [Fact]
    public async Task FR_XM_26_FR_XM_27_a_full_early_salary_is_balanced_at_month_end_and_what_was_paid_too_much_comes_back_from_the_next_month_under_the_recovery_cap()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var month = p.Rig.Period;
        var days = month.End.DayNumber - month.Start.DayNumber + 1;
        var basic = 2_000m * days; // 2,000 a day in this month
        var employee = await p.EmployeeAsync(basic, p.Offline("cash"));
        var release = month.Start.AddDays(14);
        var parts = await PartsAsync(p.Rig);
        await p.Rig.SettingAsync("hrm.loan.recovery_cap_percent", 5);

        // Off by default; switched on only by two people, whatever hrm.pay.change_approval says (it is off in this company).
        var refused = await CreateAsync(p.Rig, month.Id, release, parts, employmentIds: [employee], share: 100m);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.switched_off"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        await SwitchAsync(p.Rig.Group, on: true);

        // The run: its terms have no default, its one person is reserved, and no share or amount is in the stage log.
        var empty = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = month.Id, kind = "early_salary", employmentIds = new[] { employee } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, empty.Status);
        Assert.Contains("earlySalary.recoveryComponentId", empty.Body, StringComparison.Ordinal);
        var taxed = await CreateAsync(p.Rig, month.Id, release, parts with { Payment = p.Basic.Id }, employmentIds: [employee], share: 100m);
        Assert.Contains("errors.hrm.pay.early.payment_component", taxed.Body, StringComparison.Ordinal); // it counts in a base (R-2101)
        var early = await CreatedAsync(p.Rig, month.Id, release, parts, employmentIds: [employee], share: 100m);
        Assert.DoesNotContain("100", await _h.ScalarAsync<string>("select (stage_log -> 0)::jsonb - 'at' - 'by' #>> '{}' from hrm.pay_runs where id = $1", Ct, early), StringComparison.Ordinal);
        await CalculatedAsync(p.Rig, early);

        // Projected: nothing happened yet after the release date, so the whole month: 2,000 x days; all of it is paid; the result holds that one line and attendance is not locked (FR-XM-26).
        Assert.Equal((basic, 1L), (await p.NetAsync(early, employee), await LinesOfAsync(early, employee)));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_periods where pay_period_id = $1 and (status = 'locked' or locked_at is not null)", Ct, month.Id));
        var list = await _h.GetAsync(p.Rig.Manager, $"{Runs}/{early}/early-releases", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var row = Assert.Single(list.Json.GetProperty("items").EnumerateArray());
        Assert.Equal((employee, "reserved", true, basic, basic), (row.GetProperty("employmentId").GetGuid(), row.GetProperty("status").GetString(), row.GetProperty("provisional").GetBoolean(),
            row.GetProperty("projectedNet").GetDecimal(), row.GetProperty("amount").GetDecimal()));
        Assert.Equal(100m, row.GetProperty("sharePercent").GetDecimal());
        var logged = await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.early_salary_releases' and actor_user_id = $1", Ct, p.Rig.Manager);
        Assert.True(logged >= 1);

        // Without the salary class: the row, never an amount (GHR-06).
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, ["hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        var hidden = await _h.GetAsync(plain, $"{Runs}/{early}/early-releases", Ct);
        Assert.True(hidden.Status == HttpStatusCode.OK, hidden.Body);
        Assert.DoesNotContain("projectedNet", hidden.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("sharePercent", hidden.Body, StringComparison.Ordinal);

        // Locked: the ledger opens with the amount, dated the release date; paid on that date; never reopened, by the API or by any login (control 8).
        await LockAsync(p.Rig, early);
        Assert.Equal($"released|paid|{Money(basic)}|{PayRunRig.Iso(release)}", await _h.ScalarAsync<string>("""
            select r.status || '|' || t.kind || '|' || t.amount || '|' || to_char(t.txn_date, 'YYYY-MM-DD') from hrm.early_salary_releases r join hrm.early_salary_transactions t on t.release_id = r.id where r.pay_run_id = $1
            """, Ct, early));
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{early}/reopen", new { reason = "mistake" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.no_reopen"), (reopen.Status, reopen.Json.GetProperty("title").GetString()));
        Assert.True((await p.BatchesAsync(early)).Status == HttpStatusCode.OK);
        Assert.Equal(PayRunRig.Iso(release), await _h.ScalarAsync<string>("select to_char(value_date, 'YYYY-MM-DD') from hrm.payment_batches where pay_run_id = $1", Ct, early));
        foreach (var login in Logins)
        {
            await RefusedAsync(login, ["ck_pay_run_early_salary_final", "ck_pay_run_locked", "ck_pay_runs_lock"], "update hrm.pay_runs set status = 'calculated' where id = $1", early);
            await RefusedAsync(login, ["ck_early_salary_releases_rules"], "update hrm.early_salary_releases set paid_amount = 1 where pay_run_id = $1", early);
            await RefusedAsync(login, ["ck_early_salary_releases_rules"], "delete from hrm.early_salary_releases where pay_run_id = $1", early);
        }

        AfterMonth(month);

        // Then three days of unpaid leave. Month end: 2,000 x (days − 3), all of it already paid; net 0; 6,000 is carried forward, never a negative net.
        await UnpaidLeaveAsync(p.Rig, employee, release.AddDays(1), 3);
        var regular = await p.Rig.RunAsync(month.Id);
        await CalculatedAsync(p.Rig, regular);
        Assert.Equal((basic - 6_000m, basic - 6_000m, 0m), await FiguresAsync(regular, employee));
        Assert.Equal(basic, await BalanceAsync(early)); // nothing is posted before the lock
        await LockAsync(p.Rig, regular);
        Assert.Equal(6_000m, await BalanceAsync(early));

        // R-2302 (S1.82b): there is no earlier month to compare with, and the report still says per person what was taken off; without the salary class it says no amount (GHR-06), and each view is logged.
        const string Views = "select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and actor_user_id = $1";
        var before = await _h.ScalarAsync<long>(Views, Ct, p.Rig.Manager);
        var report = await _h.GetAsync(p.Rig.Manager, $"{Runs}/{regular}/variance", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, report.Json.GetProperty("compareTo").ValueKind);
        var taken = report.Json.GetProperty("earlyPaid");
        var person = Assert.Single(taken.GetProperty("employees").EnumerateArray());
        Assert.Equal((employee, basic - 6_000m, basic - 6_000m, 1), (person.GetProperty("employmentId").GetGuid(), person.GetProperty("alreadyPaid").GetDecimal(), taken.GetProperty("alreadyPaid").GetDecimal(),
            taken.GetProperty("total").GetInt32()));
        Assert.Equal(before + 1, await _h.ScalarAsync<long>(Views, Ct, p.Rig.Manager));
        var masked = await _h.GetAsync(plain, $"{Runs}/{regular}/variance", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        Assert.DoesNotContain("alreadyPaid", masked.Body, StringComparison.Ordinal);

        // Nothing is left to pay for anybody: asking for the batches makes none and marks the run paid, so the period can close (R-2109).
        var nothing = await p.BatchesAsync(regular);
        Assert.True(nothing.Status == HttpStatusCode.OK, nothing.Body);
        Assert.Equal((0, "paid"), (nothing.Json.GetProperty("items").GetArrayLength(), nothing.Json.GetProperty("runStatus").GetString()));
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, regular));

        // The next month: 5% of the gross at most (R-2096), the rest waits; the line names the month it was paid early.
        var later = await LaterPeriodAsync(p.Rig);
        AfterMonth(later);
        var next = await p.Rig.RunAsync(later.Id);
        await CalculatedAsync(p.Rig, next);
        var part = basic * 0.05m;
        Assert.Equal((basic, part, basic - part), await FiguresAsync(next, employee));
        Assert.Equal(PayRunRig.Iso(month.Start), await _h.ScalarAsync<string>("""
            select to_char(l.period_start, 'YYYY-MM-DD') from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2
            """, Ct, next, parts.Recovery));
        await LockAsync(p.Rig, next);
        Assert.Equal(6_000m - part, await BalanceAsync(early));

        // A reopened run gives back what it took; the recalculation and the second lock take it again, once.
        var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        var asked = await _h.PostAsync(maker, $"{Runs}/{next}/reopen", new { reason = "Overtime was wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await ApproveAsync(checker, asked);
        Assert.Equal(6_000m, await BalanceAsync(early));
        await p.Rig.AskAsync(next, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await p.Rig.RunJobsAsync();
        await LockAsync(p.Rig, next);
        Assert.Equal(6_000m - part, await BalanceAsync(early));

        // The ledger is append-only and never below zero, whatever the login (FR-XM-05).
        foreach (var login in Logins)
        {
            await RefusedAsync(login, ["ck_early_salary_transactions_balance"], """
                insert into hrm.early_salary_transactions (id, company_id, release_id, kind, amount, txn_date, pay_run_id, result_id, created_at, created_by)
                select $1, r.company_id, r.id, 'recovered', -1000000, current_date, $3, x.id, now(), r.created_by from hrm.early_salary_releases r
                join hrm.pay_results x on x.pay_run_id = $3 and x.employment_id = r.employment_id where r.pay_run_id = $2
                """, Guid.CreateVersion7(), early, next);
        }
    }

    [Fact]
    public async Task FR_HRM_PAY_13_GHR_06_R_2522_roles_are_not_merged_across_people_in_the_amounts_paid_early()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var month = p.Rig.Period;
        var one = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var two = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var early = await CreatedAsync(p.Rig, month.Id, month.Start.AddDays(14), parts, employmentIds: [one, two], share: 50m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);
        AfterMonth(month);
        var regular = await p.Rig.RunAsync(month.Id);
        await CalculatedAsync(p.Rig, regular);

        // Every result without the salary class, and the person's own result with it.
        var user = await _h.UserAsync(Ct);
        await _h.ScalarAsync<object>("update hrm.employments set user_ref = $1 where id = $2 returning id", Ct, user, one);
        var from = p.Rig.Today.AddDays(-1);
        string[] read = ["hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_results.read"];
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, read, [("*", "all")], [("hrm.pay_results", "class:salary", "hidden")]), null, from, null, Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, read, [("*", "own")], [("hrm.pay_results", "class:salary", "read_only")]), null, from, null, Ct);
        var own = await _h.GetAsync(user, $"{Runs}/{regular}/variance", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        var taken = own.Json.GetProperty("earlyPaid");
        var row = Assert.Single(taken.GetProperty("employees").EnumerateArray());
        Assert.Equal((one, 1, row.GetProperty("alreadyPaid").GetDecimal()), (row.GetProperty("employmentId").GetGuid(), taken.GetProperty("total").GetInt32(), taken.GetProperty("alreadyPaid").GetDecimal()));
        Assert.DoesNotContain(two.ToString(), own.Body, StringComparison.Ordinal);
        var other = await _h.GetAsync(user, $"{Runs}/{regular}/variance?employmentId={two}", Ct);
        Assert.DoesNotContain("alreadyPaid", other.Body, StringComparison.Ordinal);

        var paged = await _h.GetAsync(p.Rig.Manager, $"{Runs}/{regular}/variance?limit=1", Ct);
        Assert.Equal((1, 2), (paged.Json.GetProperty("earlyPaid").GetProperty("employees").GetArrayLength(), paged.Json.GetProperty("earlyPaid").GetProperty("total").GetInt32()));
    }

    // ------------------------------------------------------------------ one per period, the order of the runs, exclusion, cancellation, reversal

    [Fact]
    public async Task FR_XM_05_FR_XM_27_one_early_release_a_period_whose_run_can_be_changed_cancelled_or_reversed_before_payment_and_never_passes_the_regular_run()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var one = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var two = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var (period, release) = (p.Rig.Period, p.Rig.Period.Start.AddDays(14));

        // By unit: both people of the unit. A second release of the period is refused for a named person, and nobody is left for the unit.
        var both = await CreatedAsync(p.Rig, period.Id, release, parts, unitIds: [p.Rig.Place.OrgUnit], cap: 25_000m);
        Assert.Equal(2L, await ReleasesAsync(both, "reserved"));
        var again = await CreateAsync(p.Rig, period.Id, release, parts, employmentIds: [one], share: 50m);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.already_released"), (again.Status, again.Json.GetProperty("title").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync(p.Rig, period.Id, release, parts, unitIds: [p.Rig.Place.OrgUnit], share: 50m)).Status);

        // Taken out of the run, the person is never put back (as in every off-cycle run) but may get another; that run is cancelled, and a third one pays them.
        await CalculatedAsync(p.Rig, both);
        Assert.Equal((25_000m, 25_000m), (await p.NetAsync(both, one), await p.NetAsync(both, two))); // up to the cap
        await ResolveAsync(p.Rig, both, "exclude", one);
        Assert.Equal((1L, 1L), (await ReleasesAsync(both, "reserved"), await ReleasesAsync(both, "cancelled")));
        var dropped = await CreatedAsync(p.Rig, period.Id, release, parts, employmentIds: [one], share: 80m);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{both}/flags/resolve", new { action = "include", employmentIds = new[] { one }, reason = "after all" }, Ct)).Status);
        var cancelled = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{dropped}/cancel", new { reason = "not now" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal(1L, await ReleasesAsync(dropped, "cancelled"));
        var own = await CreatedAsync(p.Rig, period.Id, release, parts, employmentIds: [one], cap: 25_000m);
        await CalculatedAsync(p.Rig, own);

        // No salary hold on an early run; its figures are provisional, so a what-if refuses it (R-2108).
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(manager, $"{Runs}/{both}/holds", new { employmentId = one, reason = "wait" }, Ct)).Status);
        var whatIf = await _h.PostAsync(manager, "/api/hrm/pay/whatif", new { runId = own, changes = new[] { new { kind = "raise", percent = 10, validFrom = PayRunRig.Iso(period.Start), componentIds = new[] { p.Basic.Id } } } }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.provisional"), (whatIf.Status, whatIf.Json.GetProperty("title").GetString()));

        AfterMonth(period);

        // The regular run was calculated before the early run locked: it no longer agrees with the ledger and is sent back at its lock (R-2104).
        var regular = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, regular);
        Assert.Equal(60_000m, await p.NetAsync(regular, one));
        await LockAsync(p.Rig, both);
        await LockAsync(p.Rig, own);
        var late = await CreateAsync(p.Rig, period.Id, release, parts, employmentIds: [one], share: 50m);
        Assert.Equal("errors.hrm.pay.early.regular_calculated", late.Json.GetProperty("title").GetString());
        await ApprovedAsync(p.Rig, regular);
        var sentBack = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.release_changed"), (sentBack.Status, sentBack.Json.GetProperty("title").GetString()));
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, regular));

        // Before payment one early result is reversed by a second person: its balance is zero, it counts no more, and no correction run pays it again (R-2103).
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, both, two);
        var reversal = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "Wrong person" }, Ct);
        Assert.True(reversal.Status == HttpStatusCode.Accepted, reversal.Body);
        await ApproveAsync(manager, reversal);
        Assert.Equal((1L, 1L), (await ReleasesAsync(both, "reversed"), await ReleasesAsync(own, "released")));
        var correction = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = period.Id, kind = "correction" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, correction.Status);

        // Month end: 60,000 − 25,000 = 35,000 for the one, the whole 40,000 for the other.
        await p.Rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await p.Rig.RunJobsAsync();
        Assert.Equal((35_000m, 40_000m), (await p.NetAsync(regular, one), await p.NetAsync(regular, two)));
        await LockAsync(p.Rig, regular);
        Assert.Equal((0m, 0m), (await BalanceAsync(both), await BalanceAsync(own)));

        // An early result a locked run already took off cannot be reversed any more.
        var taken = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, own, one);
        var tooLate = await _h.PostAsync(manager, $"/api/hrm/pay-results/{taken}/reverse", new { reason = "too late" }, Ct);
        Assert.Contains("errors.hrm.pay.early.recovered", tooLate.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task R_2104_FR_XM_32_an_early_run_calculated_first_cannot_lock_once_the_month_is_final_and_nobody_approves_their_own_early_salary(bool elsewhere)
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var early = await CreatedAsync(p.Rig, p.Rig.Period.Id, p.Rig.Period.Start.AddDays(14), parts, employmentIds: [employee], share: 100m);
        await CalculatedAsync(p.Rig, early);

        // The person paid is a payroll approver: the run's approval never comes to them.
        var self = await _h.UserAsync(Ct, null, "payroll_approver");
        await _h.LinkAsync(employee, self, elsewhere, Ct);
        var other = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.True((await _h.PostAsync(p.Rig.Manager, $"{Runs}/{early}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{early}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' order by (t.assignee_user_id = $2) desc nulls last limit 1
            """, Ct, early, other);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(self, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(other, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);

        AfterMonth(p.Rig.Period);

        // The regular run of the month is made and locked meanwhile: the early run is sent back, nothing is paid twice.
        var regular = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, regular);
        await LockAsync(p.Rig, regular);
        var refused = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{early}/lock", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.period_final"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        Assert.Equal((0L, 60_000m), (await ReleasesAsync(early, "released"), await p.NetAsync(regular, employee)));
    }

    [Fact]
    public async Task R_2100_every_day_without_a_known_result_is_assumed_worked_for_pay_that_counts_worked_days_and_early_runs_leave_other_lists_alone()
    {
        // TEST: a basic of 30,000 and an earning of 1,000 for each worked day. No day is processed and no shift is planned, so every day of the month counts as working (R-301).
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1, thisMonth: true);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var daily = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "formula", formula: "$worked_days * 1000"));
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null), (daily.Id, 2, null, null));
        var employee = await rig.HireAsync(from);
        await rig.PayAsync(employee, structure, from, (basic.Id, 30_000m));
        await CashAsync(rig, employee, from);
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);
        var early = await CreatedAsync(rig, rig.Period.Id, rig.Period.Start.AddDays(14), parts, employmentIds: [employee], share: 50m);
        await CalculatedAsync(rig, early);
        var days = rig.Period.End.DayNumber - rig.Period.Start.DayNumber + 1;
        Assert.Equal(15_000m + (500m * days), await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1", Ct, early));

        // Off again by two people: a run already made is refused at its lock (R-2099).
        await SwitchAsync(rig.Group, on: false);
        await ApprovedAsync(rig, early);
        var refused = await _h.PostAsync(rig.Manager, $"{Runs}/{early}/lock", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.switched_off"), (refused.Status, refused.Json.GetProperty("title").GetString()));

        AfterMonth(rig.Period);

        // The month itself still reads no assumed day: the regular run counts what attendance recorded, which is nothing.
        var regular = await rig.RunAsync();
        await CalculatedAsync(rig, regular);
        Assert.Equal(30_000m, await _h.ScalarAsync<decimal>("select gross from hrm.pay_results where pay_run_id = $1", Ct, regular));
    }

    // ------------------------------------------------------------------ tax

    [Fact]
    public async Task FR_HRM_PAY_17_the_tax_of_an_early_projection_is_provisional_and_is_counted_once_by_the_regular_run()
    {
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);
        On(new DateOnly(today.Month >= 7 ? today.Year : today.Year - 1, 7, 15)); // the first month of the tax year
        var t = await TaxTestSupport.RigAsync(_h, fx, thisMonth: true);
        var rig = t.Rig;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, t.Periods[0].Start);
        await TaxTestSupport.RuleAsync(_h, rig, slab, "tax_year_start");
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var hired = t.Periods[0].Start.AddDays(-30);
        var employee = await rig.HireAsync(hired);
        await rig.PayAsync(employee, t.Structure, hired, (t.Basic, 100_000m));
        await CashAsync(rig, employee, hired);
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);

        // TEST table: 100,000 x 12 = 1,200,000: 30,000 a year, 2,500 a month. Projected net 97,500, all of it paid early; the result itself has no statutory line and no tax to date.
        var first = t.Periods[0];
        var early = await CreatedAsync(rig, first.Id, first.Start.AddDays(14), parts, employmentIds: [employee], share: 100m);
        await CalculatedAsync(rig, early);
        Assert.Equal("97500.0000|2500.0000|100000.0000|0.0000", await _h.ScalarAsync<string>("""
            select r.paid_amount || '|' || r.provisional_tax || '|' || r.projected_gross || '|' || x.tax_ytd from hrm.early_salary_releases r join hrm.pay_results x on x.pay_run_id = r.pay_run_id where r.pay_run_id = $1
            """, Ct, early));
        Assert.Equal(1L, await LinesOfAsync(early, employee));
        await LockAsync(rig, early);

        AfterMonth((first.Id, first.Start, first.End));

        // On the 3rd of the next month that month is paid early too (half), worked out before the first month's salary run exists. The first month then: the same tax once, 97,500 already paid, net 0.
        var second = t.Periods[1];
        var earlyTwo = await CreatedAsync(rig, second.Id, rig.Today, parts, employmentIds: [employee], share: 50m);
        await CalculatedAsync(rig, earlyTwo);
        var regular = await rig.RunAsync(first.Id);
        await CalculatedAsync(rig, regular);
        Assert.Equal((100_000m, 100_000m, 0m), await FiguresAsync(regular, employee));
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, regular, employee));
        await LockAsync(rig, regular);

        // R-2129 compares the tax year to date at a salary run's lock. An early run is left out of it on both sides: its own tax is provisional, so the first month locked meanwhile does not send it back.
        await LockAsync(rig, earlyTwo);
        var paid = await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1", Ct, earlyTwo);

        // Nor does it stand in the way of a certificate: nobody is withheld because the latest result is an early payment with no tax to date (R-2144).
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, ["hrm.statutory_returns.read", "hrm.pay.tax_certificate.read_all", "hrm.pay.results.read", "hrm.pay_results.read", "hrm.employments.read"], [("*", "all")], [("*", "class:salary", "editable")]), null,
            rig.Today.AddDays(-1), null, Ct);
        var certificates = await _h.GetAsync(officer, $"/api/hrm/tax-certificates?companyId={rig.Company}&taxYear={t.TaxYear}", Ct);
        Assert.True(certificates.Status == HttpStatusCode.OK, certificates.Body);
        Assert.Empty(certificates.Json.GetProperty("withheld").EnumerateArray());

        // The second salary run locks too, first time: 2,500 again (counted twice it would be less), 200,000 taxable and 5,000 of tax to date; the net is what was not paid early.
        AfterMonth((second.Id, second.Start, second.End));
        var next = await rig.RunAsync(second.Id);
        await CalculatedAsync(rig, next);
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, next, employee));
        Assert.Equal((200_000m, 5_000m), (await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1", Ct, next), await _h.ScalarAsync<decimal>("select tax_ytd from hrm.pay_results where pay_run_id = $1", Ct, next)));
        Assert.Equal(97_500m - paid, (await FiguresAsync(next, employee)).Net);
        await LockAsync(rig, next);
        Assert.Equal((0m, 0m), (await BalanceAsync(early), await BalanceAsync(earlyTwo)));
    }

    // ------------------------------------------------------------------ leaving

    [Fact]
    public async Task FR_XM_29_a_leaver_paid_early_settles_what_is_left_in_the_final_settlement_before_it_can_complete()
    {
        var rig = await SettlementRig.CreateAsync(_h, fx);
        await rig.SettlementPolicyAsync();
        await rig.GratuityPolicyAsync(grantsNone: true);
        var month = new DateOnly(rig.Today.Year, rig.Today.Month, 1);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.O.PayGroup, month);
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        var (employee, _) = await rig.HireAsync(month.AddYears(-1), 2_000m * days);
        var parts = await PartsAsync(rig.Company, rig.Hr);
        await SwitchAsync(rig.O.PayGroup, on: true);

        // 60% of the month early = 1,200 x days. The person then leaves on the 20th: 2,000 x 20 = 40,000 earned.
        var created = await _h.PostAsync(rig.Hr, Runs, new
        {
            payGroupId = rig.O.PayGroup, payPeriodId = period, kind = "early_salary", employmentIds = new[] { employee },
            earlySalary = new { releaseDate = PayRunRig.Iso(month.AddDays(14)), sharePercent = 60, reason = "Eid", paymentComponentId = parts.Payment, recoveryComponentId = parts.Recovery },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var early = created.Json.GetProperty("id").GetGuid();
        await rig.CalculateRunAsync(early);
        var locked = await rig.LockRunAsync(early);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        var paid = 1_200m * days;
        Assert.Equal(paid, await BalanceAsync(early));

        var separation = await rig.SeparationAsync(employee, "retirement", month, 0, month.AddDays(19), completed: true);
        On(month.AddMonths(1).AddDays(2));
        var id = await rig.OpenAsync(separation);
        await rig.CalculateAsync(id);
        var detail = await rig.DetailAsync(id);
        var item = SettlementRig.Item(detail, "early_salary");
        var resolved = await rig.ResolveAsync(id, item, "recovered");
        Assert.True(resolved.Status == HttpStatusCode.OK, resolved.Body);
        detail = await rig.DetailAsync(id);
        Assert.Equal(paid, SettlementRig.Line(detail, "early_salary_recovery").GetProperty("amount").GetDecimal());

        // The run: 40,000 − what was paid early; the settlement is approved and locked, and the balance is closed by the lock.
        var run = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        await rig.CalculateRunAsync(run);
        Assert.Equal((40_000m, paid, 40_000m - paid), await FiguresAsync(run, employee));
        var sent = await _h.PostAsync(rig.Maker, $"{SettlementRig.Settlements}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var decided = await rig.DecideAsync("hrm.final_settlement", id, rig.Approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        var done = await rig.LockRunAsync(run);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(0m, await BalanceAsync(early));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.early_salary_transactions t join hrm.early_salary_releases r on r.id = t.release_id where r.pay_run_id = $1 and t.kind = 'settlement_recovery' and t.source_id = $2", Ct, early, id));
    }

    [Fact]
    public async Task FR_XM_29_FR_XM_32_what_a_leaver_cannot_repay_is_written_off_by_a_second_person_and_a_projection_stops_at_the_last_working_day()
    {
        var rig = await SettlementRig.CreateAsync(_h, fx);
        await rig.SettlementPolicyAsync();
        await rig.GratuityPolicyAsync(grantsNone: true);
        var month = new DateOnly(rig.Today.Year, rig.Today.Month, 1);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.O.PayGroup, month);
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        var (employee, _) = await rig.HireAsync(month.AddYears(-1), 2_000m * days);
        var parts = await PartsAsync(rig.Company, rig.Hr);
        await SwitchAsync(rig.O.PayGroup, on: true);

        // The separation is accepted first (last day the 20th; the employment's own date is written only afterwards): the projection pays 20 days, 40,000 (R-2100).
        var separation = await rig.SeparationAsync(employee, "retirement", month, 0, month.AddDays(19), completed: false);
        var created = await _h.PostAsync(rig.Hr, Runs, new
        {
            payGroupId = rig.O.PayGroup, payPeriodId = period, kind = "early_salary", employmentIds = new[] { employee },
            earlySalary = new { releaseDate = PayRunRig.Iso(month.AddDays(14)), sharePercent = 100, reason = "Eid", paymentComponentId = parts.Payment, recoveryComponentId = parts.Recovery },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var early = created.Json.GetProperty("id").GetGuid();
        await rig.CalculateRunAsync(early);
        Assert.Equal(40_000m, await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1", Ct, early));
        Assert.True((await rig.LockRunAsync(early)).Status == HttpStatusCode.OK);
        On(month.AddMonths(1).AddDays(2));

        var id = await rig.OpenAsync(separation);
        await rig.CalculateAsync(id);
        var item = SettlementRig.Item(await rig.DetailAsync(id), "early_salary");
        var asked = await rig.ResolveAsync(id, item, "written_off", "Cannot repay", user: rig.Approver);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(40_000m, await BalanceAsync(early)); // nothing before the approval
        var approver = await _h.UserAsync(Ct, null, "payroll_manager");
        var decided = await rig.DecideAsync("hrm.settlement_writeoff", item, approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal((0m, "resolved"), (await BalanceAsync(early), await _h.ScalarAsync<string>("select status from hrm.final_settlement_items where id = $1", Ct, item)));
        Assert.Equal(40_000m, await _h.ScalarAsync<decimal>("select amount from hrm.final_settlement_items where id = $1", Ct, item));
    }

    // ------------------------------------------------------------------ slip, year to date and journal

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-28")]
    [Trait("Requirement", "FR-HRM-PAY-30")]
    public async Task FR_HRM_PAY_28_FR_HRM_PAY_30_the_early_slip_says_provisional_the_month_end_slip_shows_what_was_paid_and_the_journal_books_the_payment_on_its_own_date()
    {
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false, thisMonth: true);
        var rig = r.Pay.Rig;
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);
        var release = rig.Period.Start.AddDays(14);

        // 80% of 50,000 = 40,000.
        var early = await CreatedAsync(rig, rig.Period.Id, release, parts, employmentIds: [r.A], share: 80m);
        await CalculatedAsync(rig, early);
        await LockAsync(rig, early);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync(early)).Status);
        await r.JobsAsync();
        var slip = await _h.ScalarAsync<Guid>("select id from hrm.payslips where pay_run_id = $1 and employment_id = $2 and status = 'generated'", Ct, early, r.A);
        var view = await _h.GetAsync(r.UserA, $"/api/hrm/payslips/{slip}", Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        Assert.Equal((true, "early_salary", PayRunRig.Iso(release), 40_000m), (view.Json.GetProperty("provisional").GetBoolean(), view.Json.GetProperty("runKind").GetString(), view.Json.GetProperty("paymentDate").GetString(), view.Json.GetProperty("net").GetDecimal()));
        Assert.Equal((50_000m, 40_000m), (view.Json.GetProperty("earlySalary").GetProperty("projectedNet").GetDecimal(), view.Json.GetProperty("earlySalary").GetProperty("amount").GetDecimal()));
        Assert.Equal(0m, view.Json.GetProperty("yearToDate").GetProperty("gross").GetDecimal()); // provisional: no year to date from it
        var (exit, text) = await PayslipRig.ReadAsync(await r.BytesAsync(r.UserA, slip), null);
        Assert.Equal(0, exit);
        Assert.Contains("Early payment, provisional", text, StringComparison.Ordinal);
        Assert.Contains("40,000.00", text, StringComparison.Ordinal);
        Assert.Contains("50,000.00", text, StringComparison.Ordinal);

        AfterMonth(rig.Period);

        // Month end: 50,000, already paid 40,000, 10,000 to pay; the year's figures are the month's true ones (R-2105).
        var regular = await r.CalculatedRunAsync();
        await LockAsync(rig, regular);
        Assert.Equal((50_000m, 40_000m, 10_000m), await FiguresAsync(regular, r.A));
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync(regular)).Status);
        await r.JobsAsync();
        var month = await _h.ScalarAsync<Guid>("select id from hrm.payslips where pay_run_id = $1 and employment_id = $2 and status = 'generated'", Ct, regular, r.A);
        var monthView = (await _h.GetAsync(r.UserA, $"/api/hrm/payslips/{month}", Ct)).Json;
        Assert.False(monthView.GetProperty("provisional").GetBoolean());
        Assert.Equal((50_000m, 0m, 50_000m), (monthView.GetProperty("yearToDate").GetProperty("gross").GetDecimal(), monthView.GetProperty("yearToDate").GetProperty("deductions").GetDecimal(), monthView.GetProperty("yearToDate").GetProperty("net").GetDecimal()));
        var taken = Assert.Single(monthView.GetProperty("earlyReleases").EnumerateArray());
        Assert.Equal((40_000m, 0m), (taken.GetProperty("taken").GetDecimal(), taken.GetProperty("carriedForward").GetDecimal()));

        // The journal: one event per run and company (FR-XM-27). The early one is dated the release date, of its own fact kind; the salary is booked once, by the regular run.
        await using (var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
            await dispatcher.DrainAsync(_h.Code, Ct);
        }

        var facts = await _h.ScalarAsync<string>("""
            select string_agg(to_char(e.event_date, 'YYYY-MM-DD') || '|' || (f ->> 'kind') || '|' || (f ->> 'amount'), ',' order by e.event_date, f ->> 'kind') from itg.accounting_events e
            cross join lateral jsonb_array_elements(e.lines -> 'facts') f where e.source_id = $1
            """, Ct, early);
        Assert.StartsWith($"{PayRunRig.Iso(release)}|early_salary_payment|40000", facts, StringComparison.Ordinal);
        Assert.DoesNotContain(",", facts, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Parts(Guid Payment, Guid Recovery);

    /// <summary>The two components of an early release: not statutory, no flag at all (R-2101).</summary>
    private async Task<Parts> PartsAsync(Guid company, Guid user)
    {
        async Task<Guid> One(string kind, int order)
        {
            var code = PayRunRig.Code("E");
            var made = await _h.PostAsync(user, "/api/hrm/pay-components", new
            {
                companyId = company, code, nameI18n = new { en = "Early " + code, ur = "پیشگی " + code }, kind, payslipOrder = order, isRecurring = false, isOneTimeAllowed = true,
                version = new { validFrom = "2015-01-01", method = "manual", proRataRule = "none", statutoryFlags = new { } },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        return new Parts(await One("earning", 80), await One("deduction", 81));
    }

    private Task<Parts> PartsAsync(PayRunRig rig) => PartsAsync(rig.Company, rig.Manager);

    /// <summary>Switches early release for the pay group through the API: asked by one payroll manager, refused to them, approved by another (R-2099).</summary>
    private async Task SwitchAsync(Guid group, bool on)
    {
        var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        var asked = await _h.PutAsync(maker, $"/api/hrm/pay-groups/{group}", new { earlyReleaseEnabled = on, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.pay_groups where id = $1", Ct, group) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("earlyReleaseChange").GetProperty("requestId").GetGuid();
        Assert.Equal(!on, await _h.ScalarAsync<bool>("select early_release_enabled from hrm.pay_groups where id = $1", Ct, group));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(on, await _h.ScalarAsync<bool>("select early_release_enabled from hrm.pay_groups where id = $1", Ct, group));
    }

    private Task<Answer> CreateAsync(PayRunRig rig, Guid period, DateOnly release, Parts parts, Guid[]? employmentIds = null, Guid[]? unitIds = null, decimal? share = null, decimal? cap = null) =>
        _h.PostAsync(rig.Manager, Runs, new
        {
            payGroupId = rig.Group, payPeriodId = period, kind = "early_salary", employmentIds,
            earlySalary = new { releaseDate = PayRunRig.Iso(release), sharePercent = share, capAmount = cap, reason = "Eid", paymentComponentId = parts.Payment, recoveryComponentId = parts.Recovery, unitIds },
        }, Ct);

    private async Task<Guid> CreatedAsync(PayRunRig rig, Guid period, DateOnly release, Parts parts, Guid[]? employmentIds = null, Guid[]? unitIds = null, decimal? share = null, decimal? cap = null)
    {
        var created = await CreateAsync(rig, period, release, parts, employmentIds, unitIds, share, cap);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        return created.Json.GetProperty("id").GetGuid();
    }

    private static async Task CalculatedAsync(PayRunRig rig, Guid run)
    {
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        var summary = await rig.SummaryAsync(run);
        Assert.True(summary.GetProperty("status").GetString() == "calculated", summary.ToString());
    }

    private async Task ApproveAsync(Guid user, Answer asked)
    {
        var approved = await _h.PostAsync(user, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private async Task ResolveAsync(PayRunRig rig, Guid run, string action, Guid employment)
    {
        var done = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/flags/resolve", new { action, employmentIds = new[] { employment }, reason = "TEST " + action }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
    }

    private async Task ApprovedAsync(PayRunRig rig, Guid run)
    {
        var validated = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        await _h.PostAsync(rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = rig.Company, overrideReason = "test company, not fully set up" }, Ct); // once per company: later calls change nothing
    }

    private async Task LockAsync(PayRunRig rig, Guid run)
    {
        await ApprovedAsync(rig, run);
        var locked = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>The month after the rig's.</summary>
    private async Task<(Guid Id, DateOnly Start, DateOnly End)> LaterPeriodAsync(PayRunRig rig)
    {
        var start = rig.Period.Start.AddMonths(1);
        await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = start.Month >= 7 ? start.Year : start.Year - 1 }, Ct); // already there when the year is the rig's
        var id = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, start);
        return (id, start, await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, id));
    }

    private async Task CashAsync(PayRunRig rig, Guid employment, DateOnly from)
    {
        var account = new { action = "add", paymentMode = "cash", splitKind = "remainder", priority = 1, validFrom = PayRunRig.Iso(from) };
        var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { account }, reason = "cash", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
    }

    /// <summary>An approved unpaid leave of whole days (written as S1.32b leaves it).</summary>
    private Task UnpaidLeaveAsync(PayRunRig rig, Guid employment, DateOnly from, int days) => UnpaidLeaveAsync(_h, rig.Hr, rig.Company, employment, from, days);

    private Task UnpaidLeaveAsync(Guid hr, Guid company, Guid employment, DateOnly from, int days) => UnpaidLeaveAsync(_h, hr, company, employment, from, days);

    internal static async Task UnpaidLeaveAsync(AccessHarness _h, Guid hr, Guid company, Guid employment, DateOnly from, int days)
    {
        var type = await _h.PostAsync(hr, "/api/hrm/leave-types", new { companyId = company, code = PayRunRig.Code("UL"), nameI18n = new { en = "Unpaid leave", ur = "بلا تنخواہ رخصت" }, isPaid = false, isUnpaidDeduction = true, counting = "calendar_days", unit = "day", requiresDocument = false, isCompOff = false }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var request = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.leave_requests (id, company_id, request_no, employment_id, leave_type_id, start_date, end_date, start_part, end_part, days, file_ids, status, custom, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'TEST-' || $1::text, $3, $4, $5, $6, 'full', 'full', $7, '{}', 'approved', '{}'::jsonb, now(), $8, now(), $8)
            """, Ct, request, company, employment, type.Json.GetProperty("id").GetGuid(), from, from.AddDays(days - 1), (decimal)days, BaselineSeed.SystemUserId);
        for (var i = 0; i < days; i++)
        {
            await _h.ExecAsync("""
                insert into hrm.leave_request_days (id, company_id, leave_request_id, employment_id, leave_date, quantity, is_paid, request_status, day_kind, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, 1, false, 'approved', 'leave', now(), $6, now(), $6)
                """, Ct, Guid.CreateVersion7(), company, request, employment, from.AddDays(i), BaselineSeed.SystemUserId);
        }
    }

    private async Task<(decimal Gross, decimal Deductions, decimal Net)> FiguresAsync(Guid run, Guid employment)
    {
        var text = await _h.ScalarAsync<string>("select jsonb_build_array(gross, deductions, net)::text from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);
        using var doc = JsonDocument.Parse(text);
        return (doc.RootElement[0].GetDecimal(), doc.RootElement[1].GetDecimal(), doc.RootElement[2].GetDecimal());
    }

    private Task<long> LinesOfAsync(Guid run, Guid employment) =>
        _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and r.employment_id = $2", Ct, run, employment);

    private Task<decimal> BalanceAsync(Guid run) =>
        _h.ScalarAsync<decimal>("select coalesce(sum(t.amount), 0) from hrm.early_salary_transactions t join hrm.early_salary_releases r on r.id = t.release_id where r.pay_run_id = $1", Ct, run);

    private Task<long> ReleasesAsync(Guid run, string status) =>
        _h.ScalarAsync<long>("select count(*) from hrm.early_salary_releases where pay_run_id = $1 and status = $2", Ct, run, status);

    private static string Money(decimal value) => value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);

    private async Task RefusedAsync(string login, string[] constraints, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.True(constraints.Contains(e.ConstraintName), $"{e.SqlState} {e.ConstraintName}: {e.MessageText}");
    }
}
