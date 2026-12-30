using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.39a through the real API pipeline, the real calculation job, the real event dispatcher (consumer <c>hrm.retro_causes</c>), the real workflow and maker-checker
/// engines and a real PostgreSQL: FR-HRM-PAY-06 (a backdated revision gives one arrears line per locked period in the next run, by hand; a zero difference writes nothing;
/// the original runs and results are unchanged), FR-HRM-PAY-16 and FR-XM-26 (an approved attendance adjustment of a locked day is one retroactive adjustment and one line in
/// the next open run; applied once at the lock, refused twice by the database; a reopen lets it go), FR-HRM-PAY-33 and FR-XM-05 (never an edit of a locked result), GHR-04
/// and GHR-06 (the impact and the preview with the salary class), and the job <c>hrm.retro_calculate</c> (run again, it writes nothing new). TEST ONLY amounts; no statutory
/// value (AS-4). Dates are the harness clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class RetroTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'PAYBANK', '{"en":"Pay Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        _bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'PAYBANK'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ PAY-06: a backdated revision

    [Fact]
    public async Task FR_HRM_PAY_06_PAY_33_FR_XM_05_a_revision_three_months_back_pays_one_arrears_line_per_locked_period_in_the_next_run_and_leaves_the_originals_unchanged()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        var originals = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            originals.Add(await LockedBySqlAsync(s, s.Periods[i].Id));
        }

        var before = new Dictionary<Guid, Dictionary<Guid, (string Snapshot, string Result, string Trace, Guid ResultId, long RowVersion)>>();
        foreach (var run in originals)
        {
            before[run] = await s.Rig.HashesAsync(run);
            Assert.Equal(100_000m, await BasicOfAsync(run, employment));
        }

        await DrainAsync(employment); // the first pay arrangement's own event: nothing changed, nothing written
        Assert.Empty(await RetroRowsAsync(employment));

        // +10,000 a month from the first of the three locked periods, approved now (hrm.pay.change_approval is off in the rig).
        await ReviseAsync(s, employment, s.Periods[0].Start, 110_000m);
        await DrainAsync(employment);

        // By hand: each locked period paid BASIC 100,000 by calendar days and should have paid 110,000: one pending adjustment of 10,000 per period, cause the new compensation row.
        var assignment = await _h.ScalarAsync<Guid>("select id from hrm.compensation_assignments where employment_id = $1 and valid_from = $2", Ct, employment, s.Periods[0].Start);
        var rows = await RetroRowsAsync(employment);
        Assert.Equal(s.Periods.Take(3).Select(p => (p.Id, s.Basic.Id, 10_000m, "pending", RetroCause("hrm.compensation_assignments", assignment))).ToList(),
            rows.Select(r => (r.Period, r.Component, r.Amount, r.Status, r.Cause)).ToList());
        Assert.Equal(originals, rows.Select(r => r.OriginalRun).ToList());
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 and (payload->>'adjustments')::int = 3 and payload::text not like '%10000%'",
            RetroEvents.Calculated, employment));

        // FR-XM-05, PAY-33: the original runs, results, lines and traces are exactly as they were.
        foreach (var run in originals)
        {
            Assert.Equal(before[run], await s.Rig.HashesAsync(run));
            Assert.Equal("locked", await RunStatusAsync(run));
            Assert.Equal(100_000m, await BasicOfAsync(run, employment));
        }

        // The next open run: this month's 110,000 and one line per locked period, each naming its period (pay_result_lines.period_start).
        var next = await CalculatedAsync(s, s.Periods[3].Id);
        var lines = await LinesAsync(next, employment);
        Assert.Equal(
            [(s.Basic.Id, (DateOnly?)null, 110_000m), .. s.Periods.Take(3).Select(p => (s.Basic.Id, (DateOnly?)p.Start, 10_000m))],
            lines.Where(l => l.Component == s.Basic.Id).OrderBy(l => l.PeriodStart).Select(l => (l.Component, l.PeriodStart, l.Amount)).ToList());
        Assert.Equal(140_000m - 1_000m, await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, next, employment));
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and status = 'pending'", employment)); // read, not taken, until the lock

        // Locked through the API: the three adjustments become applied in that run, once.
        await ApprovedAsync(s, next);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{next}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and status = 'applied' and applied_in_run_id = $2", employment, next));
        Assert.Equal(3, await _h.ScalarAsync<int>("select (stage_log -> -1 ->> 'retroApplied')::int from hrm.pay_runs where id = $1", Ct, next));

        // A zero-difference revision (the same 110,000 from the second period) writes nothing: what is owed is already carried.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await ReviseAsync(s, employment, s.Periods[1].Start, 110_000m);
        await DrainAsync(employment);
        Assert.Equal(3, (await RetroRowsAsync(employment)).Count);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", RetroEvents.Calculated, employment));
    }

    // ------------------------------------------------------------------ FR-XM-27, S1.83b (R-2143): a reversed result and its correction run

    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_06_S183b_a_raise_before_during_and_after_a_correction_run_is_compared_with_the_payslip_that_stands_never_with_the_reversed_one()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var month = s.Periods[2];
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        var regular = await LockedBySqlAsync(s, month.Id);
        await DrainAsync(employment);
        await ReverseAsync(regular, employment);

        // The raise to 110,000 comes while no payslip of the month stands: nothing is owed as a difference, for the correction run pays the month whole.
        await RaiseAsync(s, employment, s.Periods[0].Start, 110_000m);
        Assert.Empty(await RetroRowsAsync(employment));
        var correction = await CorrectionAsync(s, month.Id);
        Assert.Equal(110_000m, await BasicOfAsync(correction, employment));

        // A second raise, to 112,000, while the correction run is calculated and not yet locked: its lock finds the 2,000.
        await RaiseAsync(s, employment, s.Periods[1].Start, 112_000m);
        Assert.Empty(await RetroRowsAsync(employment));
        await ApprovedAsync(s, correction);
        await LockAsync(s, correction);
        Assert.Equal([(correction, 2_000m, "pending", RetroCause("hrm.pay_runs", correction))], (await RetroRowsAsync(employment)).Select(r => (r.OriginalRun, r.Amount, r.Status, r.Cause)).ToList());

        // A third, to 115,000, after the lock: by hand 115,000 - 110,000 paid - 2,000 already carried = 3,000 (compared with the reversed 100,000 it would be 13,000).
        await RaiseAsync(s, employment, month.Start, 115_000m);
        Assert.Equal([(correction, 2_000m), (correction, 3_000m)], (await RetroRowsAsync(employment)).OrderBy(r => r.Amount).Select(r => (r.OriginalRun, r.Amount)).ToList());

        // The next month pays 115,000 and 5,000 of arrears: with the correction's 110,000 the month is 115,000.
        var next = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.Equal([((DateOnly?)null, 115_000m), (month.Start, 5_000m)], await BasicLinesAsync(s, next, employment));
    }

    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_06_S183b_a_reversal_takes_back_the_differences_already_written_or_paid_so_the_correction_run_pays_the_month_once()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var (first, second) = (s.Periods[1], s.Periods[2]);
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        var firstRun = await LockedBySqlAsync(s, first.Id);
        await DrainAsync(employment);
        await RaiseAsync(s, employment, first.Start, 110_000m);
        Assert.Equal((10_000m, "pending"), (await RetroRowsAsync(employment)).Select(r => (r.Amount, r.Status)).Single());

        // The second month pays 110,000 and the first month's 10,000 (applied at its lock).
        var secondRun = await CalculatedAsync(s, second.Id);
        await ApprovedAsync(s, secondRun);
        await LockAsync(s, secondRun);
        Assert.Equal([((DateOnly?)null, 110_000m), (first.Start, 10_000m)], await BasicLinesAsync(s, secondRun, employment));

        // The first month's result is reversed: its paid difference is taken back in the reversal, and nothing more is written while no correction run has been made.
        await ReverseAsync(firstRun, employment);
        Assert.Equal([(-10_000m, "pending"), (10_000m, "applied")], (await RetroRowsAsync(employment)).OrderBy(r => r.Amount).Select(r => (r.Amount, r.Status)).ToList());
        await RaiseAsync(s, employment, second.Start, 120_000m); // the second month owes 10,000 more, the first nothing
        Assert.Equal([(-10_000m, first.Id), (10_000m, first.Id), (10_000m, second.Id)], (await RetroRowsAsync(employment)).OrderBy(r => r.Amount).ThenBy(r => r.Period == second.Id).Select(r => (r.Amount, r.Period)).ToList());
        var third = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.Equal([((DateOnly?)null, 120_000m), (first.Start, -10_000m), (second.Start, 10_000m)], await BasicLinesAsync(s, third, employment));

        // The correction run then pays the first month whole, 110,000, and writes no difference: 110,000 + (110,000 + 10,000) + (120,000 - 10,000 + 10,000) = 110,000 + 120,000 + 120,000.
        var correction = await CorrectionAsync(s, first.Id);
        Assert.Equal(110_000m, await BasicOfAsync(correction, employment));
        await ApprovedAsync(s, correction);
        await LockAsync(s, correction);
        Assert.Equal(3, (await RetroRowsAsync(employment)).Count);
    }

    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_06_S183b_a_correction_that_is_itself_reversed_stands_for_nothing_and_the_next_correction_run_does()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var month = s.Periods[2];
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        var regular = await LockedBySqlAsync(s, month.Id);
        await DrainAsync(employment);
        await ReverseAsync(regular, employment);
        var correction = await CorrectionAsync(s, month.Id);
        await ApprovedAsync(s, correction);
        await LockAsync(s, correction);
        await RaiseAsync(s, employment, s.Periods[0].Start, 110_000m);
        Assert.Equal((correction, 10_000m), (await RetroRowsAsync(employment)).Select(r => (r.OriginalRun, r.Amount)).Single());

        // Reversed too: its difference is taken back; a raise now writes nothing for the month.
        await ReverseAsync(correction, employment);
        Assert.Equal(0m, (await RetroRowsAsync(employment)).Sum(r => r.Amount));
        await RaiseAsync(s, employment, s.Periods[1].Start, 112_000m);
        Assert.Equal(2, (await RetroRowsAsync(employment)).Count);

        // The second correction run pays 112,000; a raise after it is compared with that one.
        var again = await CorrectionAsync(s, month.Id);
        Assert.Equal(112_000m, await BasicOfAsync(again, employment));
        await ApprovedAsync(s, again);
        await LockAsync(s, again);
        await RaiseAsync(s, employment, month.Start, 115_000m);
        var rows = await RetroRowsAsync(employment);
        Assert.Equal(3_000m, rows.Sum(r => r.Amount));
        Assert.Equal((again, 3_000m), rows.Where(r => r.OriginalRun == again).Select(r => (r.OriginalRun, r.Amount)).Single());
    }

    /// <summary>
    /// Review S1.83b H1, in its order: reversed, then a day of the month corrected, then the correction run. The run pays the attendance as it was locked (FR-XM-26), so the corrected day is owed as a
    /// difference, whether it was corrected up (one more day worked, +100) or down (a worked day was none, -100).
    /// </summary>
    [Theory]
    [InlineData(false, "present", 480, 100)]
    [InlineData(true, "absent", 0, -100)]
    public async Task FR_XM_27_FR_XM_26_FR_HRM_PAY_16_S183b_a_day_corrected_between_the_reversal_and_the_correction_run_is_paid_or_recovered_once(bool worked, string corrected, int minutes, int owed)
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var month = s.Periods[2];
        var day = month.Start.AddDays(9);
        var employment = await EmployeeAsync(s, 50_000m, s.Periods[0].Start.AddDays(-60));
        if (worked)
        {
            var attendance = Guid.CreateVersion7();
            await _h.ExecAsync("""
                insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, pay_group_id, id, start_date, end_date, 'open', now(), created_by, now(), created_by from hrm.pay_periods where id = $2
                """, Ct, attendance, month.Id);
            await _h.ExecAsync("""
                insert into hrm.attendance_days (id, company_id, employment_id, work_date, day_type, result, worked_minutes, late_minutes, early_minutes, overtime_minutes, explanation, processed_at,
                                                 period_id, created_at, created_by, updated_at, updated_by)
                select $1, company_id, id, $3, 'working', 'present', 480, 0, 0, 0, '{}'::jsonb, now(), $4, now(), created_by, now(), created_by from hrm.employments where id = $2
                """, Ct, Guid.CreateVersion7(), employment, day, attendance);
        }

        var regular = await LockedBySqlAsync(s, month.Id);
        await DrainAsync(employment);
        await ReverseAsync(regular, employment);
        await AdjustedDayAsync(employment, day, corrected, minutes);
        Assert.Empty(await RetroRowsAsync(employment)); // no payslip stands: nothing to compare with yet

        var correction = await CorrectionAsync(s, month.Id);
        Assert.Equal(50_000m + (worked ? 100m : 0m), await BasicOfAsync(correction, employment)); // the locked days
        await ApprovedAsync(s, correction);
        await LockAsync(s, correction);
        Assert.Equal((correction, s.DayPay.Id, (decimal)owed, "pending"), (await RetroRowsAsync(employment)).Select(r => (r.OriginalRun, r.Component, r.Amount, r.Status)).Single());
        var next = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.Equal((s.DayPay.Id, (DateOnly?)month.Start, (decimal)owed), (await LinesAsync(next, employment)).Single(l => l.PeriodStart is not null));
    }

    /// <summary>
    /// The two steps of a reversal together (#387's review M1 and S1.83b, R-2143): a payslip that paid a claim, one line of which the company has paid to the card issuer since, is reversed after a backdated
    /// raise. The claim waits again without that line, and the difference worked out for the raise is taken back: the correction run pays the raise, nothing pays the line twice.
    /// </summary>
    [Fact]
    public async Task FR_XM_27_FR_HRM_EXP_08_FR_HRM_PAY_06_S183b_a_reversed_payslip_lets_go_of_the_line_the_company_paid_on_the_card_and_takes_its_difference_back()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var month = s.Periods[2];
        var employment = await EmployeeAsync(s, 50_000m, s.Periods[0].Start.AddDays(-60));
        var (claim, day) = await ClaimOfTwoLinesAsync(s, employment, month, 120m, 45m);
        var regular = await LockedBySqlAsync(s, month.Id);
        await DrainAsync(employment);
        Assert.Equal(165m, await ReimbursedAsync(regular, employment));
        await RaiseAsync(s, employment, month.Start, 56_000m);
        Assert.Equal(6_000m, (await RetroRowsAsync(employment)).Sum(r => r.Amount));

        // The statement comes when the money of both lines is already in the locked run: listed, nothing recovered (R-2051).
        var statement = await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin", "finance_approver", "payroll_manager"), "/api/hrm/card-statements", new
        {
            companyId = s.Rig.Company, statementRef = PayRunRig.Code("ST"), currencyCode = await _h.ScalarAsync<string>("select trim(currency_code) from hrm.expense_claims where id = $1", Ct, claim), paidBy = "company",
            lines = new[] { new { date = PayRunRig.Iso(day), amount = 120m, employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment) } },
        }, Ct);
        Assert.True(statement.Status == HttpStatusCode.Created, statement.Body);
        Assert.Equal((1, 1), (statement.Json.GetProperty("matched").GetInt32(), statement.Json.GetProperty("alreadyReimbursed").GetInt32()));

        await ReverseAsync(regular, employment);
        Assert.Equal("120.0000|false|45.0000", await _h.ScalarAsync<string>("""
            select c.company_paid_total || '|' || (select bool_or(l.already_reimbursed) from hrm.card_statement_lines l join hrm.expense_claim_lines x on x.id = l.claim_line_id where x.claim_id = c.id)
                   || '|' || (select sum(i.amount) from hrm.pay_inputs i where i.source_id = c.id and i.status = 'pending') from hrm.expense_claims c where c.id = $1
            """, Ct, claim));
        Assert.Equal(0m, (await RetroRowsAsync(employment)).Where(r => r.Status != "cancelled").Sum(r => r.Amount));

        var correction = await CorrectionAsync(s, month.Id);
        Assert.Equal(56_000m, await BasicOfAsync(correction, employment));
        await ApprovedAsync(s, correction);
        await LockAsync(s, correction);
        Assert.Equal(0m, (await RetroRowsAsync(employment)).Where(r => r.Status != "cancelled").Sum(r => r.Amount));
        Assert.Equal(45m, await ReimbursedAsync(correction, employment)
            + await _h.ScalarAsync<decimal>("select coalesce(sum(amount), 0) from hrm.pay_inputs where source_id = $1 and status = 'pending'", Ct, claim)); // paid or still waiting, once
    }

    // ------------------------------------------------------------------ PAY-16, FR-XM-26: an attendance adjustment of a locked day

    [Fact]
    public async Task FR_HRM_PAY_16_FR_XM_26_FR_XM_06_an_approved_attendance_adjustment_is_one_retro_adjustment_and_one_line_in_the_next_run_applied_once_and_released_by_a_reopen()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 50_000m, s.Periods[0].Start.AddDays(-60));
        var original = s.Periods[2];
        var target = s.Periods[3];
        var originalRun = await LockedBySqlAsync(s, original.Id);
        var originalHashes = await s.Rig.HashesAsync(originalRun);
        await DrainAsync(employment);

        // HR asks for a correction of a locked day (S1.31): the day was not recorded; it was a full day present. Someone else approves it.
        var day = original.Start.AddDays(9);
        var hr = await _h.UserAsync(Ct);
        var everyHr = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, everyHr, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var asked = await _h.PostAsync(hr, "/api/hrm/attendance/adjustments", new
        {
            employmentId = employment, kind = "attendance", reason = "The day was worked; the device was down", days = new[] { new { date = PayRunRig.Iso(day), result = "present", workedMinutes = 480 } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var adjustment = asked.Json.GetProperty("id").GetGuid();
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(target.Id, await _h.ScalarAsync<Guid>("select target_pay_period_id from hrm.attendance_adjustments where id = $1", Ct, adjustment));
        await DispatchAsync(async () => await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1", employment) > 0);

        // By hand: DAY_PAY is 100 per worked day; the locked period had no worked day on that date, the corrected one has one: +100, one adjustment for the cause.
        var row = Assert.Single(await RetroRowsAsync(employment));
        Assert.Equal((original.Id, s.DayPay.Id, 100m, "pending", RetroCause("hrm.attendance_adjustments", adjustment), originalRun), (row.Period, row.Component, row.Amount, row.Status, row.Cause, row.OriginalRun));
        Assert.Equal(originalHashes, await s.Rig.HashesAsync(originalRun));

        // The next open run takes it as one line naming the original period.
        var next = await CalculatedAsync(s, target.Id);
        var arrears = (await LinesAsync(next, employment)).Where(l => l.PeriodStart is not null).ToList();
        Assert.Equal((s.DayPay.Id, (DateOnly?)original.Start, 100m), (Assert.Single(arrears).Component, arrears[0].PeriodStart, arrears[0].Amount));

        // Locked through the API: applied once, naming the run; the attendance adjustment is applied with it (S1.31's "applied once a run used it").
        await ApprovedAsync(s, next);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{next}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal($"applied|{next}", await _h.ScalarAsync<string>("select status || '|' || applied_in_run_id from hrm.retro_adjustments where id = $1", Ct, row.Id));
        Assert.Equal($"applied|{next}", await _h.ScalarAsync<string>("select status || '|' || applied_in_run_id from hrm.attendance_adjustments where id = $1", Ct, adjustment));

        // FR-XM-05, -06: applying it again (in another run, or the same row twice), changing its amount or removing it is refused by the database for every login.
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await RefusedAsync(login, "ck_retro_adjustments_apply_once", "update hrm.retro_adjustments set applied_in_run_id = $2 where id = $1", row.Id, originalRun);
            await RefusedAsync(login, "ck_retro_adjustments_apply_once", "update hrm.retro_adjustments set amount = amount + 1 where id = $1", row.Id);
            await RefusedAsync(login, "ck_retro_adjustments_apply_once", "update hrm.retro_adjustments set status = 'pending', applied_in_run_id = null where id = $1", row.Id); // its run is locked
            await RefusedAsync(login, "ck_retro_adjustments_apply_once", "delete from hrm.retro_adjustments where id = $1", row.Id);
        }

        // A new adjustment is written pending only, for a final result, never zero.
        await RefusedAsync(TenantLogins.Owner, "ck_retro_adjustments_apply_once", """
            insert into hrm.retro_adjustments (id, company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, amount, currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, 0, currency_code, 'pending', now(), created_by, now(), created_by, 1 from hrm.retro_adjustments where id = $1
            """, row.Id);

        // The reopen of that run (two payroll managers) lets it go: pending again, no run named; recalculated, approved and locked again, it is applied again.
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var reopen = await _h.PostAsync(maker, $"{Runs}/{next}/reopen", new { reason = "The overtime rate was wrong" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{reopen.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        Assert.Equal("calculated", await RunStatusAsync(next));
        Assert.Equal("pending|", await _h.ScalarAsync<string>("select status || '|' || coalesce(applied_in_run_id::text, '') from hrm.retro_adjustments where id = $1", Ct, row.Id));
        Assert.Equal(1, await _h.ScalarAsync<int>("select (stage_log -> -1 ->> 'retroReleased')::int from hrm.pay_runs where id = $1", Ct, next));
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.attendance_adjustments where id = $1", Ct, adjustment)); // S1.31: its status only moves forward

        await s.Rig.AskAsync(next, "recalculate", new { freshSnapshot = true });
        await s.Rig.RunJobsAsync();
        await ApprovedAsync(s, next);
        var again = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{next}/lock", null, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal($"applied|{next}", await _h.ScalarAsync<string>("select status || '|' || applied_in_run_id from hrm.retro_adjustments where id = $1", Ct, row.Id));
        Assert.Single(await LinesAsync(next, employment), l => l.PeriodStart is not null);
    }

    [Fact]
    public async Task FR_HRM_PAY_16_a_run_whose_adjustment_another_run_applied_since_its_calculation_is_sent_back_and_never_pays_it_twice()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 80_000m, s.Periods[0].Start.AddDays(-60));
        await LockedBySqlAsync(s, s.Periods[0].Id);
        await LockedBySqlAsync(s, s.Periods[1].Id);
        await DrainAsync(employment);
        await ReviseAsync(s, employment, s.Periods[0].Start, 81_000m);
        await DispatchAsync(async () => await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1", employment) == 2);

        // Two open runs read the same pending adjustments (an early run of a later period): the first to lock takes them, the other is sent back at its lock.
        var third = await CalculatedAsync(s, s.Periods[2].Id);
        var fourth = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.Equal(2, (await LinesAsync(fourth, employment)).Count(l => l.PeriodStart is not null));
        await ApprovedAsync(s, third);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{third}/lock", null, Ct)).Status);
        await ApprovedAsync(s, fourth);
        var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{fourth}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.pay.run.retro_changed", refused.Json.GetProperty("title").GetString());
        Assert.Equal(2, refused.Json.GetProperty("retroChanged").GetInt32());
        Assert.Equal("calculated", await RunStatusAsync(fourth));

        // Calculated again, the later run no longer reads them (they are the earlier run's), and it locks.
        await s.Rig.AskAsync(fourth, "recalculate", new { freshSnapshot = true });
        await s.Rig.RunJobsAsync();
        Assert.DoesNotContain(await LinesAsync(fourth, employment), l => l.PeriodStart is not null);
        await ApprovedAsync(s, fourth);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{fourth}/lock", null, Ct)).Status);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and applied_in_run_id = $2", employment, third));
    }

    // ------------------------------------------------------------------ review S1.39a findings 1 to 3 (regressions)

    [Fact]
    public async Task FR_HRM_PAY_16_FR_XM_06_review_1_a_reopened_original_recalculated_with_the_raise_takes_its_arrears_back_so_nothing_is_paid_twice()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        await LockedBySqlAsync(s, s.Periods[0].Id);
        await LockedBySqlAsync(s, s.Periods[1].Id);
        var third = await LockedBySqlAsync(s, s.Periods[2].Id);
        await DrainAsync(employment);
        await ReviseAsync(s, employment, s.Periods[0].Start, 110_000m);
        await DrainAsync(employment);
        Assert.Equal(3, (await RetroRowsAsync(employment)).Count);

        // Month 3 is reopened by two payroll managers and calculated again with fresh data: it now pays 110,000 itself, and months 1 and 2 as arrears.
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var reopen = await _h.PostAsync(maker, $"{Runs}/{third}/reopen", new { reason = "A raise was approved late" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{reopen.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        await s.Rig.AskAsync(third, "recalculate", new { freshSnapshot = true });
        await s.Rig.RunJobsAsync();
        await ApprovedAsync(s, third);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{third}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        var lines = await LinesAsync(third, employment);
        Assert.Equal(110_000m, lines.Single(l => l.Component == s.Basic.Id && l.PeriodStart is null).Amount);
        Assert.Equal([s.Periods[0].Start, s.Periods[1].Start], lines.Where(l => l.PeriodStart is not null).Select(l => l.PeriodStart!.Value).ToList());

        // The lock worked month 3 out again: its +10,000 adjustment is now taken back by -10,000 (cause: the run), so the next run pays nothing more for month 3.
        var rows = await RetroRowsAsync(employment);
        Assert.Equal([(10_000m, "pending"), (-10_000m, "pending")], rows.Where(r => r.Period == s.Periods[2].Id).OrderByDescending(r => r.Amount).Select(r => (r.Amount, r.Status)).ToList());
        Assert.Equal(RetroCause("hrm.pay_runs", third), rows.Single(r => r.Amount < 0).Cause);
        Assert.All(rows.Where(r => r.Period != s.Periods[2].Id), r => Assert.Equal("applied", r.Status));
        var fourth = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.DoesNotContain(await LinesAsync(fourth, employment), l => l.PeriodStart is not null);
        Assert.Equal(110_000m, await BasicOfAsync(fourth, employment));

        // Review finding 7: the two that cancel out leave no line, yet the lock applies both, so the pending list empties.
        await ApprovedAsync(s, fourth);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{fourth}/lock", null, Ct)).Status);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and applied_in_run_id = $2", employment, fourth));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1 and status = 'pending'", employment));
    }

    [Fact]
    public async Task FR_HRM_PAY_06_review_2_a_raise_approved_while_the_months_run_is_open_is_worked_out_at_its_lock_and_paid_in_the_next_run()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 100_000m, s.Periods[0].Start.AddDays(-60));
        await LockedBySqlAsync(s, s.Periods[0].Id);
        await LockedBySqlAsync(s, s.Periods[1].Id);
        var third = await CalculatedAsync(s, s.Periods[2].Id);
        await DrainAsync(employment);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await ReviseAsync(s, employment, s.Periods[0].Start, 110_000m);
        await DrainAsync(employment);
        Assert.Equal(2, (await RetroRowsAsync(employment)).Count); // months 1 and 2 are locked; month 3's run is still open

        // Month 3 is approved and locked as calculated (100,000): the lock works it out again and writes its 10,000 (cause: the run).
        await ApprovedAsync(s, third);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{third}/lock", null, Ct)).Status);
        Assert.Equal(100_000m, await BasicOfAsync(third, employment));
        var rows = await RetroRowsAsync(employment);
        Assert.Equal((10_000m, "pending", RetroCause("hrm.pay_runs", third)), rows.Where(r => r.Period == s.Periods[2].Id).Select(r => (r.Amount, r.Status, r.Cause)).Single());

        // The next run pays the three months, one line each.
        var fourth = await CalculatedAsync(s, s.Periods[3].Id);
        Assert.Equal(s.Periods.Take(3).Select(p => ((DateOnly?)p.Start, 10_000m)).ToList(),
            (await LinesAsync(fourth, employment)).Where(l => l.PeriodStart is not null).OrderBy(l => l.PeriodStart).Select(l => (l.PeriodStart, l.Amount)).ToList());
    }

    [Fact]
    public async Task FR_HRM_PAY_06_review_3_a_locked_period_that_cannot_be_worked_out_is_told_to_payroll_and_never_written()
    {
        var s = await StageAsync();
        var employment = await EmployeeAsync(s, 90_000m, s.Periods[0].Start.AddDays(-60));
        var run = await CalculatedAsync(s, s.Periods[1].Id);
        // A run whose stored snapshot of the employee is missing (as a run calculated before snapshots were kept would be).
        await _h.ExecAsync("update hrm.pay_run_employees set snapshot = 'null'::jsonb where pay_run_id = $1 and employment_id = $2", Ct, run, employment);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        await DrainAsync(employment);
        await ReviseAsync(s, employment, s.Periods[1].Start, 95_000m);
        await DrainAsync(employment);
        Assert.Empty(await RetroRowsAsync(employment));
        var payload = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, RetroEvents.Incomplete, employment);
        Assert.Contains("errors.hrm.pay.retro.no_snapshot", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("95000", payload, StringComparison.Ordinal);
        await DispatchAsync(async () => await CountAsync("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2 and link like '%' || $3::text || '%'", officer, RetroEvents.Incomplete, employment) > 0);
    }

    // ------------------------------------------------------------------ GHR-04, GHR-06: impact and preview; the job

    [Fact]
    public async Task GHR_04_GHR_06_the_impact_names_the_locked_periods_and_the_preview_shows_the_difference_per_component_without_writing_and_only_with_the_salary_class()
    {
        var s = await StageAsync();
        var employment = await EmployeeAsync(s, 60_000m, s.Periods[0].Start.AddDays(-60));
        await LockedBySqlAsync(s, s.Periods[1].Id);
        await LockedBySqlAsync(s, s.Periods[2].Id);

        // GHR-04: the payroll answer to a change dated in the second period: those two periods are locked (arrears in the next open run).
        var answer = await InCustomerScopeAsync(async sp => await sp.GetServices<IEmploymentChangeImpact>().Single(m => m.ModuleCode == "payroll")
            .AnalyseAsync(new EmploymentChange(employment, s.Rig.Company, "transfer", s.Periods[1].Start, s.Periods[1].Start, false), Ct));
        Assert.Equal([(s.Periods[1].Start, s.Periods[1].End, true), (s.Periods[2].Start, s.Periods[2].End, true)], answer.Periods.Select(p => (p.From, p.To, p.Locked)).ToList());
        Assert.Equal(["hrm.pay.retro.impact.arrears_next_run"], answer.Notes);

        // The preview of a proposed +5,000 from the second period, by hand: 5,000 per locked period on BASIC; nothing is written.
        var body = new { employmentId = employment, proposal = new { validFrom = PayRunRig.Iso(s.Periods[1].Start), lines = new[] { new { componentId = s.Basic.Id, amount = 65_000m } } } };
        var preview = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay/retro/preview", body, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        var periods = preview.Json.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal([s.Periods[1].Id, s.Periods[2].Id], periods.Select(p => p.GetProperty("payPeriodId").GetGuid()).ToList());
        Assert.All(periods, p =>
        {
            var d = Assert.Single(p.GetProperty("differences").EnumerateArray());
            Assert.Equal((s.Basic.Id, 60_000m, 65_000m, 0m, 5_000m), (d.GetProperty("componentId").GetGuid(), d.GetProperty("paid").GetDecimal(), d.GetProperty("shouldBe").GetDecimal(),
                d.GetProperty("adjusted").GetDecimal(), d.GetProperty("difference").GetDecimal()));
            Assert.NotEmpty(p.GetProperty("steps").EnumerateArray());
        });
        Assert.Equal(10_000m, Assert.Single(preview.Json.GetProperty("totals").EnumerateArray()).GetProperty("difference").GetDecimal());
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.retro_adjustments where employment_id = $1", employment));
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results' and 'retro' = any(fields)", s.Rig.Manager));

        // The facts as they stand: nothing owed.
        var current = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay/retro/preview", new { employmentId = employment }, Ct);
        Assert.True(current.Status == HttpStatusCode.OK, current.Body);
        Assert.All(current.Json.GetProperty("periods").EnumerateArray(), p => Assert.Empty(p.GetProperty("differences").EnumerateArray()));

        // GHR-06: without the salary class, refused; without the results permission, refused; another company's view, not found; a bad body, the fields.
        var noSalary = await _h.UserAsync(Ct);
        await _h.AssignAsync(noSalary, await _h.RoleAsync(Ct, ["hrm.pay.results.read", "hrm.pay_results.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var hidden = await _h.PostAsync(noSalary, "/api/hrm/pay/retro/preview", body, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, hidden.Status);
        Assert.Equal("errors.hrm.pay.retro.salary_class_required", hidden.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct), "/api/hrm/pay/retro/preview", body, Ct)).Status);
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.RoleAsync(Ct, ["hrm.pay.results.read", "hrm.pay_results.read"], [("*", "own")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other, "/api/hrm/pay/retro/preview", body, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay/retro/preview", new { proposal = new { lines = new[] { new { amount = 1m } } } }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_06_the_job_writes_what_no_event_announced_and_a_cause_or_a_run_worked_out_again_writes_nothing_new()
    {
        var s = await StageAsync();
        var employment = await EmployeeAsync(s, 70_000m, s.Periods[0].Start.AddDays(-60));
        var other = await EmployeeAsync(s, 30_000m, s.Periods[0].Start.AddDays(-60));
        await LockedBySqlAsync(s, s.Periods[1].Id);
        await LockedBySqlAsync(s, s.Periods[2].Id);
        await DrainAsync(employment);
        await DrainAsync(other);
        await ReviseAsync(s, employment, s.Periods[1].Start, 71_500m);

        // The job for the company from the second period, before the event is dispatched (as when a change raised none): 1,500 per locked period, cause the job run.
        await using (var jobs = await s.Rig.JobsAsync())
        {
            var run = await jobs.QueueAsync(RetroCodes.Job, new { from = PayRunRig.Iso(s.Periods[1].Start) }, requestedBy: s.Rig.Manager, actor: s.Rig.Manager, company: s.Rig.Company, ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
            Assert.Equal("succeeded", await jobs.ScalarAsync<string>("select status from job.runs where id = $1", Ct, null, run));
            var rows = await RetroRowsAsync(employment);
            Assert.Equal([(s.Periods[1].Id, 1_500m, RetroCause("hrm.retro_calculate", run)), (s.Periods[2].Id, 1_500m, RetroCause("hrm.retro_calculate", run))],
                rows.Select(r => (r.Period, r.Amount, r.Cause)).ToList());
            Assert.Empty(await RetroRowsAsync(other)); // nothing changed for the other employee

            // The event of the revision, then the job again: nothing new.
            await DrainAsync(employment);
            await jobs.QueueAsync(RetroCodes.Job, new { from = PayRunRig.Iso(s.Periods[0].Start), employment_id = employment }, requestedBy: s.Rig.Manager, actor: s.Rig.Manager, company: s.Rig.Company, ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
            Assert.Equal(2, (await RetroRowsAsync(employment)).Count);
            Assert.Equal(0L, await jobs.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = $1 and r.company_id = $2 and r.status <> 'succeeded'",
                Ct, null, RetroCodes.Job, s.Rig.Company));
        }

        // A run without a company or a first date fails with its key.
        await using var failing = await s.Rig.JobsAsync();
        var missing = await failing.QueueAsync(RetroCodes.Job, new { }, requestedBy: s.Rig.Manager, actor: s.Rig.Manager, company: s.Rig.Company, ct: Ct);
        await failing.RunUntilIdleAsync(failing.Worker(), Ct);
        Assert.Equal("errors.hrm.pay.retro.from_required", await failing.ScalarAsync<string>("select error from job.runs where id = $1", Ct, null, missing));
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Stage(PayRunRig Rig, (Guid Id, string Code) Basic, (Guid Id, string Code) Deduction, (Guid Id, string Code) DayPay, Guid Structure, List<(Guid Id, DateOnly Start, DateOnly End)> Periods);

    private sealed record RetroRow(Guid Id, Guid Period, Guid OriginalRun, Guid Component, decimal Amount, string Status, string Cause);

    private static string RetroCause(string type, Guid id) => type + ":" + id;

    /// <summary>
    /// A company of its own (TEST ONLY): BASIC fixed by calendar days, a fixed deduction of 1,000, DAY_PAY 100 per worked day ($worked_days); the four monthly periods up to the
    /// rig's (last month): three that will be locked and the next open one; account changes need nobody else.
    /// </summary>
    private async Task<Stage> StageAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var target = rig.Period.Start.AddMonths(-3);
        var year = target.Month >= 7 ? target.Year : target.Year - 1;
        await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = year }, Ct); // the earlier tax year, when the three reach into it
        var periods = new List<(Guid, DateOnly, DateOnly)>();
        for (var start = rig.Period.Start.AddMonths(-3); start <= rig.Period.Start; start = start.AddMonths(1))
        {
            var id = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, start);
            periods.Add((id, start, await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, id)));
        }

        var from = periods[0].Item2.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var deduction = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var dayPay = await rig.ComponentAsync("earning", 3, PayRunRig.Version(from, "formula", formula: "$worked_days * 100"));
        var structure = await rig.StructureAsync(periods[0].Item2.AddDays(-120), (basic.Id, 1, null, null), (deduction.Id, 2, 1_000m, null), (dayPay.Id, 3, null, null));
        return new Stage(rig, basic, deduction, dayPay, structure, periods);
    }

    private async Task<Guid> EmployeeAsync(Stage s, decimal basic, DateOnly payFrom)
    {
        var start = s.Periods[0].Start.AddDays(-400);
        var employment = await s.Rig.HireAsync(start);
        await s.Rig.PayAsync(employment, s.Structure, payFrom, (s.Basic.Id, basic));
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(start),
        };
        var added = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    private async Task ReviseAsync(Stage s, Guid employment, DateOnly from, decimal basic)
    {
        var done = await _h.PostAsync(s.Rig.Manager, $"/api/hrm/employments/{employment}/compensation", new
        {
            structureId = s.Structure, validFrom = PayRunRig.Iso(from), reasonCode = "increment", lines = new[] { new { componentId = s.Basic.Id, amount = basic } },
        }, Ct);
        Assert.True(done.Status == HttpStatusCode.Created, done.Body);
    }

    /// <summary>A locked day corrected by HR and approved by someone else (S1.31), its event handled by the retro consumer.</summary>
    private async Task AdjustedDayAsync(Guid employment, DateOnly day, string result, int minutes)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var hr = await _h.UserAsync(Ct);
        var everyHr = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, everyHr, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var asked = await _h.PostAsync(hr, "/api/hrm/attendance/adjustments", new
        {
            employmentId = employment, kind = "attendance", reason = "TEST the day was recorded wrong", days = new[] { new { date = PayRunRig.Iso(day), result, workedMinutes = minutes } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var adjustment = asked.Json.GetProperty("id").GetGuid();
        await DispatchAsync(async () => await CountAsync("""
            select count(*) from hrm.outbox_messages o where o.event_type = 'hrm.attendance.adjustment_approved' and o.payload::text like '%' || $1 || '%'
              and exists (select 1 from hrm.inbox_messages i where i.message_id = o.id and i.consumer = $2)
            """, adjustment.ToString(), RetroCodes.Consumer) == 1);
    }

    /// <summary>An approved claim of two lines paid through payroll, its input waiting for the month (what S1.42's approval leaves); the day of its lines.</summary>
    private async Task<(Guid Claim, DateOnly Day)> ClaimOfTwoLinesAsync(Stage s, Guid employment, (Guid Id, DateOnly Start, DateOnly End) month, decimal first, decimal second)
    {
        var component = await s.Rig.ComponentAsync("reimbursement", 80, new { validFrom = PayRunRig.Iso(s.Periods[0].Start.AddDays(-400)), method = "manual", proRataRule = "none", statutoryFlags = new { } }, oneTime: true);
        var (category, claim, input, day) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), month.Start.AddDays(4));
        await _h.ExecAsync("""
            insert into hrm.expense_categories (id, company_id, code, name_i18n, reimbursement_component_id, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST travel"}', $4, now(), $5, now(), $5, 1)
            """, Ct, category, s.Rig.Company, PayRunRig.Code("CAT"), component.Id, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.expense_claims (id, company_id, claim_no, employment_id, currency_code, total_amount, reimburse_via, status, approved_total, payment_status, needs_finance, branch_id,
                                            created_at, created_by, updated_at, updated_by, row_version)
            select $1, g.company_id, $2, $3, g.currency_code, $4, 'payroll', 'approved', $4, 'pending', false, $5, now(), $6, now(), $6, 1 from hrm.pay_groups g where g.id = $7
            """, Ct, claim, PayRunRig.Code("EXP"), employment, first + second, s.Rig.Place.Branch, BaselineSeed.SystemUserId, s.Rig.Group);
        foreach (var amount in new[] { first, second })
        {
            await _h.ExecAsync("""
                insert into hrm.expense_claim_lines (id, company_id, claim_id, category_id, expense_date, amount, approved_amount, cost_allocation, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, $6, $6, '{}', now(), $7, now(), $7, 1)
                """, Ct, Guid.CreateVersion7(), s.Rig.Company, claim, category, day, amount, BaselineSeed.SystemUserId);
        }

        await _h.ExecAsync("""
            insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, c.company_id, c.employment_id, $2, $3, c.approved_total, c.currency_code, 'expense_claim', c.id, 'pending', now(), $4, now(), $4, 1 from hrm.expense_claims c where c.id = $5
            """, Ct, input, month.Id, component.Id, BaselineSeed.SystemUserId, claim);
        await _h.ExecAsync("update hrm.expense_claims set pay_input_id = $2 where id = $1", Ct, claim, input);
        return (claim, day);
    }

    private Task<decimal> ReimbursedAsync(Guid run, Guid employment) => _h.ScalarAsync<decimal>("""
        select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id join hrm.pay_components c on c.id = l.component_id
        where r.pay_run_id = $1 and r.employment_id = $2 and c.kind = 'reimbursement'
        """, Ct, run, employment);

    /// <summary>A result reversed before payment: asked by a payroll officer, approved by a payroll manager (FR-XM-32).</summary>
    private async Task ReverseAsync(Guid run, Guid employment)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST keyed wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>The correction run of a period, calculated by the real job: it pays the reversed results of the period again.</summary>
    private async Task<Guid> CorrectionAsync(Stage s, Guid period)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var created = await _h.PostAsync(s.Rig.Manager, Runs, new { payGroupId = s.Rig.Group, payPeriodId = period, kind = "correction" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", await RunStatusAsync(run));
        return run;
    }

    private async Task LockAsync(Stage s, Guid run)
    {
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>A pay revision a minute later, with its event handled by the retro consumer (each one starts later than the last: a pay arrangement never replaces a newer one).</summary>
    private async Task RaiseAsync(Stage s, Guid employment, DateOnly from, decimal basic)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await ReviseAsync(s, employment, from, basic);
        await DrainAsync(employment);
    }

    private async Task<List<(DateOnly? PeriodStart, decimal Amount)>> BasicLinesAsync(Stage s, Guid run, Guid employment) =>
        [.. (await LinesAsync(run, employment)).Where(l => l.Component == s.Basic.Id).OrderBy(l => l.PeriodStart).Select(l => (l.PeriodStart, l.Amount))];

    private async Task GoLiveAsync(Stage s)
    {
        var live = await _h.PostAsync(s.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = s.Rig.Company, overrideReason = "test company, not fully set up" }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
    }

    private static async Task<Guid> CalculatedAsync(Stage s, Guid period)
    {
        var run = await s.Rig.RunAsync(period);
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await s.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        return run;
    }

    /// <summary>A run of the period calculated by the real job, then finalized by SQL as the lock leaves it (a locked run of an earlier month: the original of the arrears).</summary>
    private async Task<Guid> LockedBySqlAsync(Stage s, Guid period)
    {
        var run = await CalculatedAsync(s, period);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
        return run;
    }

    /// <summary>Validated by the payroll manager of the rig, sent for review and approved by a payroll approver (who prepared nothing, FR-XM-32).</summary>
    private async Task ApprovedAsync(Stage s, Guid run)
    {
        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var reviewed = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        var decided = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("approved", await RunStatusAsync(run));
    }

    private async Task DispatchAsync(Func<Task<bool>> done)
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 40 && !await done(); pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        Assert.True(await done(), "the events were not handled");
    }

    /// <summary>Dispatches until every compensation event of the employment is handled by the retro consumer (the set-up's first pay arrangement included).</summary>
    private Task DrainAsync(Guid employment) => DispatchAsync(async () =>
        await CountAsync("select count(*) from hrm.outbox_messages o where o.event_type = $1 and o.aggregate_id = $2 and not exists (select 1 from hrm.inbox_messages i where i.message_id = o.id and i.consumer = $3)",
            PayEvents.CompensationChanged, employment, RetroCodes.Consumer) == 0);

    private async Task<List<RetroRow>> RetroRowsAsync(Guid employment)
    {
        var text = await _h.ScalarAsync<string>("""
            select coalesce(jsonb_agg(jsonb_build_object('id', a.id, 'period', a.original_pay_period_id, 'run', a.original_run_id, 'component', a.component_id, 'amount', a.amount,
                                                         'status', a.status, 'cause', a.cause_type || ':' || coalesce(a.cause_id::text, '')) order by p.start_date, a.id), '[]')::text
            from hrm.retro_adjustments a join hrm.pay_periods p on p.id = a.original_pay_period_id where a.employment_id = $1
            """, Ct, employment);
        return [.. JsonDocument.Parse(text).RootElement.EnumerateArray().Select(e => new RetroRow(e.GetProperty("id").GetGuid(), e.GetProperty("period").GetGuid(), e.GetProperty("run").GetGuid(),
            e.GetProperty("component").GetGuid(), e.GetProperty("amount").GetDecimal(), e.GetProperty("status").GetString()!, e.GetProperty("cause").GetString()!))];
    }

    private async Task<List<(Guid Component, DateOnly? PeriodStart, decimal Amount)>> LinesAsync(Guid run, Guid employment)
    {
        var text = await _h.ScalarAsync<string>("""
            select coalesce(jsonb_agg(jsonb_build_object('c', l.component_id, 'p', l.period_start, 'a', l.amount) order by l.component_id, l.period_start nulls first), '[]')::text
            from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and r.employment_id = $2
            """, Ct, run, employment);
        return [.. JsonDocument.Parse(text).RootElement.EnumerateArray().Select(e => (e.GetProperty("c").GetGuid(),
            e.GetProperty("p").ValueKind == JsonValueKind.Null ? (DateOnly?)null : DateOnly.Parse(e.GetProperty("p").GetString()!, System.Globalization.CultureInfo.InvariantCulture), e.GetProperty("a").GetDecimal()))];
    }

    private Task<decimal> BasicOfAsync(Guid run, Guid employment) =>
        _h.ScalarAsync<decimal>("select gross from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private Task<long> CountAsync(string sql, params object?[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private Task<string> RunStatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    private async Task RefusedAsync(string login, string constraint, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }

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

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
