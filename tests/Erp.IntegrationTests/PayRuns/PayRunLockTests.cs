using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.38b through the real API pipeline, the real access engine, the real workflow and maker-checker engines, the real calculation job and a real PostgreSQL:
/// FR-HRM-PAY-10 and FR-ADM-ONB-03 (the lock needs the company's payroll go-live; every stage move is in the stage log), FR-HRM-PAY-30 (one finalized event whose totals
/// equal the results, by component and cost allocation, no employee amount), FR-HRM-PAY-33 and FR-XM-05 (a locked run's rows never change for any login), BR-10 and the
/// S1.38a review finding 4 (a blocking flag found again at the lock sends the run back), FR-HRM-PAY-14, FR-XM-26 and FR-XM-32 (reopen with a reason and a second person,
/// attendance stays locked, an override on the exception report; refused after a payment line or a loan recovery: FR-XM-27), the loan posting in the lock (S1.41), paid
/// with the expense payment return (S1.42), posted and close with the pay period (ruling Q5) and the closed-period guard. Dates are the harness clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class PayRunLockTests(TenancyFixture fx) : IAsyncLifetime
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

    // ------------------------------------------------------------------ lock and finalize (PAY-10, PAY-30, PAY-33, FR-ADM-ONB-03, S1.41)

    [Fact]
    public async Task FR_HRM_PAY_10_PAY_30_PAY_33_FR_ADM_ONB_03_lock_needs_go_live_posts_loans_and_publishes_one_finalized_event_whose_totals_equal_the_results()
    {
        var s = await StageAsync();
        var first = await EmployeeAsync(s, 50_000m);
        var second = await EmployeeAsync(s, 72_500m);
        var left = await EmployeeAsync(s, 40_000m);
        var borrower = await EmployeeAsync(s, 90_000m);
        await InputsAsync(s, (first, 3_333.3333m));
        var (loan, installment) = await LoanAsync(s, borrower, 7_500m);
        var run = await CalculatedAsync(s);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { left }, reason = "Left before pay day" }, Ct)).Status);
        await ApprovedAsync(s, run);

        // FR-ADM-ONB-03 (S1.18 ruling Q4, S1.38 ruling Q6): no lock before the company's payroll go-live; the run stays approved.
        var early = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.pay.run.not_live", early.Json.GetProperty("title").GetString());
        Assert.Equal("approved", await RunStatusAsync(run));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_approver"), $"{Runs}/{run}/lock", null, Ct)).Status);

        await GoLiveAsync(s);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal("locked", locked.Json.GetProperty("status").GetString());
        Assert.Equal(1, locked.Json.GetProperty("loans").GetProperty("recovered").GetInt32());
        Assert.Equal("locked", await RunStatusAsync(run));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Status); // once

        // S1.41 in the lock's transaction: the installment is recovered with its ledger entry and event.
        Assert.Equal("deducted", await _h.ScalarAsync<string>("select status from hrm.loan_installments where id = $1", Ct, installment));
        Assert.Equal(-7_500m, await _h.ScalarAsync<decimal>("select amount from hrm.loan_transactions where loan_id = $1 and kind = 'recovery'", Ct, loan));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.loan.installment_recovered' and aggregate_id = $1", Ct, loan));

        // The employees' copy follows the run; the excluded one keeps cancelled (the exclusion constraint ignores it); the consumed input stays the run's.
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status = 'locked'", Ct, run));
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select run_status from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, left));
        Assert.Equal(run, await _h.ScalarAsync<Guid>("select consumed_by_run_id from hrm.pay_inputs where employment_id = $1 and status = 'consumed'", Ct, first));

        // PAY-30: exactly one finalized event; its totals equal the results, by component and by cost allocation; no employment or result id is in it.
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));
        using var payload = JsonDocument.Parse(await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));
        var e = payload.RootElement;
        Assert.Equal(await _h.ScalarAsync<decimal>("select sum(net) from hrm.pay_results where pay_run_id = $1", Ct, run), e.GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Equal(await _h.ScalarAsync<decimal>("select sum(gross) from hrm.pay_results where pay_run_id = $1", Ct, run), e.GetProperty("totals").GetProperty("gross").GetDecimal());
        Assert.Equal(3, e.GetProperty("totals").GetProperty("results").GetInt32());
        Assert.Equal(s.Rig.Company, e.GetProperty("company_id").GetGuid());
        Assert.Equal(s.Rig.Period.Id, e.GetProperty("pay_period_id").GetGuid());
        var byComponent = e.GetProperty("by_component").EnumerateArray().ToDictionary(c => c.GetProperty("component_id").GetGuid(), c => c.GetProperty("amount").GetDecimal());
        var lines = await LineSumsAsync(run);
        Assert.Equal(lines, byComponent);
        foreach (var (component, amount) in lines)
        {
            Assert.Equal(amount, e.GetProperty("by_allocation").EnumerateArray().Where(a => a.GetProperty("component_id").GetGuid() == component).Sum(a => a.GetProperty("amount").GetDecimal()));
        }

        Assert.All(e.GetProperty("by_allocation").EnumerateArray(), a => Assert.Equal(s.Rig.Place.OrgUnit, a.GetProperty("department_id").GetGuid()));
        var text = payload.RootElement.GetRawText();
        foreach (var id in new[] { first, second, borrower }.Concat(await _h.ScalarAsync<Guid[]>("select array_agg(id) from hrm.pay_results where pay_run_id = $1", Ct, run)))
        {
            Assert.DoesNotContain(id.ToString(), text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(1, e.GetProperty("loans").GetProperty("recovered").GetInt32());
        var stages = await StagesAsync(run);
        Assert.Equal("locked", stages[^1]);
        Assert.Equal(s.Rig.Manager.ToString(), await _h.ScalarAsync<string>("select stage_log -> -1 ->> 'by' from hrm.pay_runs where id = $1", Ct, run));

        // PAY-33, FR-XM-05: for every login the locked run's rows never change, and the run never goes back except by the recorded reopen.
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, first);
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_results set net = net + 1 where id = $1", result);
            await RefusedAsync(login, "ck_pay_run_locked", "delete from hrm.pay_result_lines where result_id = $1", result);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_traces set engine_version = 'x' where result_id = $1", result);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_run_employees set validation_flags = '{}' where pay_run_id = $1", run);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_run_employees set run_status = 'cancelled' where pay_run_id = $1 and employment_id = $2", run, first);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_runs set status = 'approved' where id = $1", run);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_runs set total_net = total_net + 1 where id = $1", run);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_runs set status = 'calculated', reopened_reason = 'no log entry' where id = $1", run);
            await RefusedAsync(login, "ck_pay_run_locked", "update hrm.pay_runs set stage_log = '[]'::jsonb where id = $1", run);
            await RefusedAsync(login, "ck_pay_run_locked", "delete from hrm.pay_runs where id = $1", run);
        }
    }

    [Fact]
    public async Task BR_10_FR_HRM_PAY_33_the_lock_sends_the_run_back_when_its_results_changed_since_approval_or_a_blocking_flag_appeared()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var stays = await EmployeeAsync(s, 50_000m);
        var loses = await EmployeeAsync(s, 60_000m);
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);

        // A result changed after the approval (written outside the engine): the fingerprint of the approval no longer matches.
        await _h.ExecAsync("update hrm.pay_results set row_version = row_version + 1 where pay_run_id = $1 and employment_id = $2", Ct, run, stays);
        var changed = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, changed.Status);
        Assert.Equal("errors.hrm.pay.run.changed_since_approval", changed.Json.GetProperty("title").GetString());
        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.True(await _h.ScalarAsync<bool>("select workflow_instance_id is null from hrm.pay_runs where id = $1", Ct, run));
        Assert.Equal("lock_refused", (await StagesAsync(run))[^1]);

        // Approved again; then the payout account of one employee ends before the lock (S1.38a review finding 4): blocking again, back to calculated with the flag.
        await ApprovedAsync(s, run);
        await _h.ExecAsync("update hrm.employee_bank_accounts set valid_to = $2 where employment_id = $1", Ct, loses, s.Rig.Period.Start);
        var blocked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Equal("errors.hrm.pay.run.blocking_at_lock", blocked.Json.GetProperty("title").GetString());
        Assert.Equal(1, blocked.Json.GetProperty("blocking").GetInt32());
        Assert.Equal(loses, Assert.Single(blocked.Json.GetProperty("employmentIds").EnumerateArray()).GetGuid());
        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.Contains("missing_bank", await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, loses));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));
        Assert.Equal(["approved", "lock_refused", "approved", "lock_refused"], (await StagesAsync(run)).Where(x => x is "approved" or "lock_refused").ToList());
    }

    // ------------------------------------------------------------------ reopen (PAY-14, FR-XM-26, FR-XM-27, FR-XM-32)

    [Fact]
    public async Task FR_HRM_PAY_14_FR_XM_26_FR_XM_32_reopen_needs_a_reason_and_a_second_person_returns_to_calculated_keeps_attendance_locked_and_is_an_override()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        await EmployeeAsync(s, 50_000m);
        await EmployeeAsync(s, 61_000m);
        var run = await LockedAsync(s);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = " " }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/reopen", new { reason = "Wrong rate" }, Ct)).Status); // no elevated permission
        // A rejected request leaves the run locked and a new one may be asked.
        var first = await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "Not sure yet" }, Ct);
        Assert.True(first.Status == HttpStatusCode.Accepted, first.Body);
        var rejected = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{first.Json.GetProperty("requestId").GetGuid()}/reject", new { reason = "Say what is wrong" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("locked", await RunStatusAsync(run));
        var asked = await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "The overtime rate was wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal("locked", await RunStatusAsync(run)); // nothing changes before the second person
        var again = await _h.PostAsync(checker, $"{Runs}/{run}/reopen", new { reason = "Twice" }, Ct);
        Assert.Equal("errors.hrm.pay.run.reopen_waiting", again.Json.GetProperty("title").GetString());

        // FR-XM-32: the person who asked never approves it.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal("locked", await RunStatusAsync(run));
        var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Agreed: no payment yet" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.Equal("The overtime rate was wrong", await _h.ScalarAsync<string>("select reopened_reason from hrm.pay_runs where id = $1", Ct, run));
        Assert.True(await _h.ScalarAsync<bool>("select workflow_instance_id is null from hrm.pay_runs where id = $1", Ct, run));
        var stages = await StagesAsync(run);
        Assert.Equal(["locked", "reopen_requested", "reopen_requested", "reopened"], stages.TakeLast(4).ToList());
        Assert.Equal(checker.ToString(), await _h.ScalarAsync<string>("select stage_log -> -1 ->> 'by' from hrm.pay_runs where id = $1", Ct, run));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status <> 'calculated'", Ct, run));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.reopened' and aggregate_id = $1 and payload ->> 'reason' = 'The overtime rate was wrong'", Ct, run));
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.pay_run.reopened' and details -> 'payload' ->> 'kind' = 'override'
               and details -> 'payload' ->> 'pay_run_id' = $1 and details -> 'payload' ->> 'reason' = 'The overtime rate was wrong'
            """, Ct, run.ToString()));

        // FR-XM-26: the attendance period stays locked for the run, and HR's attendance reopen (S1.31) cannot cancel a run that was finalized once (review S1.38b
        // finding 2); nor can anybody by hand. Recalculation finds the period locked and the run is validated, approved and locked again.
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.attendance_periods where pay_period_id = $1", Ct, s.Rig.Period.Id));
        var attendance = await _h.PostAsync(maker, $"/api/hrm/attendance/periods/{s.Rig.Period.Id}/reopen-request", new { reason = "A punch is missing" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, attendance.Status);
        Assert.Equal("errors.hrm.attendance.lock.run_final", attendance.Json.GetProperty("title").GetString());
        await RefusedAsync(TenantLogins.ReadWrite, "ck_pay_run_locked", "update hrm.pay_runs set status = 'cancelled' where id = $1", run);
        await RefusedAsync(TenantLogins.ReadWrite, "ck_pay_run_locked", "update hrm.pay_runs set reopened_reason = null where id = $1", run);
        await s.Rig.AskAsync(run, "recalculate", new { acceptOpenItems = true });
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", await RunStatusAsync(run));
        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        await ReviewAndApproveAsync(s, run);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Status);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));
    }

    [Fact]
    public async Task FR_HRM_PAY_14_FR_XM_27_reopen_is_refused_after_a_payment_line_or_a_loan_recovery_use_an_adjustment_or_an_off_cycle_run()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var paid = await EmployeeAsync(s, 50_000m);
        var run = await LockedAsync(s);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");

        // A payment line of the run in a batch that is not cancelled (S1.40 writes them; written here as it will).
        var batch = await PaymentLineAsync(run, paid);
        var refused = await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "Too late" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.pay.run.reopen_after_payment", refused.Json.GetProperty("title").GetString());
        await ReopenBySqlRefusedAsync(run, "Too late");

        // The batch cancelled, the run could be reopened; a loan recovered at the lock forbids it (a recovered installment never changes, R-335).
        await _h.ExecAsync("update hrm.payment_lines set batch_status = 'cancelled' where batch_id = $1", Ct, batch);
        await _h.ExecAsync("update hrm.payment_batches set status = 'cancelled' where id = $1", Ct, batch);
        var s2 = await StageAsync();
        await GoLiveAsync(s2);
        var borrower = await EmployeeAsync(s2, 80_000m);
        await LoanAsync(s2, borrower, 5_000m);
        var run2 = await LockedAsync(s2);
        var loans = await _h.PostAsync(maker, $"{Runs}/{run2}/reopen", new { reason = "Wrong rate" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, loans.Status);
        Assert.Equal("errors.hrm.pay.run.reopen_loans_recovered", loans.Json.GetProperty("title").GetString());
        await ReopenBySqlRefusedAsync(run2, "Wrong rate");

        // Without either, the first run's reopen is accepted for the second person.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "Batch cancelled, rate wrong" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ paid, posted, close and the closed period (ruling Q5, Build items 8 and 9)

    [Fact]
    public async Task FR_HRM_PAY_10_close_needs_paid_and_posted_closes_the_period_opens_the_next_and_a_closed_period_takes_nothing_new()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var claimant = await EmployeeAsync(s, 50_000m);
        var borrower = await EmployeeAsync(s, 52_000m);
        var claim = await PayrollClaimAsync(s, claimant, 1_250m);
        var (loan, _) = await LoanAsync(s, borrower, 2_000m);
        var run = await LockedAsync(s);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");

        var early = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.pay.run.not_closable", early.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/close", null, Ct)).Status);

        // Paid (S1.40 through the contract): the run is paid and the expense claim it paid is reimbursed (S1.42, R-183); the same call twice changes nothing.
        var marked = await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, null, Ct));
        Assert.Equal(new PayRunStageAnswer(true, null, "paid"), marked);
        Assert.Equal(new PayRunStageAnswer(false, null, "paid"), await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, null, Ct)));
        Assert.Equal("reimbursed", await _h.ScalarAsync<string>("select status from hrm.expense_claims where id = $1", Ct, claim));
        Assert.Equal("paid", await _h.ScalarAsync<string>("select payment_status from hrm.expense_claims where id = $1", Ct, claim));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status <> 'paid'", Ct, run));

        // With the journal required (the default), close waits for posting (S1.45 through the contract); then the run and its period close and the next opens.
        var waiting = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.Equal("errors.hrm.pay.run.not_closable", waiting.Json.GetProperty("title").GetString());
        Assert.False(waiting.Json.GetProperty("posted").GetBoolean());
        var export = Guid.CreateVersion7();
        Assert.Equal(new PayRunStageAnswer(true, null, "posted"), await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPostedAsync(run, export, s.Rig.Admin, null, Ct)));
        Assert.Equal(export.ToString(), await _h.ScalarAsync<string>("select stage_log -> -1 ->> 'exportId' from hrm.pay_runs where id = $1", Ct, run));
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{run}/reopen", new { reason = "Too late" }, Ct);
        Assert.Equal("errors.hrm.pay.run.reopen_after_payment", reopen.Json.GetProperty("title").GetString());
        var next = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date > $2 order by start_date limit 1", Ct, s.Rig.Group, s.Rig.Period.End);
        var closed = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.Equal("closed", await RunStatusAsync(run));
        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.pay_periods where id = $1", Ct, s.Rig.Period.Id));
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.pay_periods where id = $1", Ct, next));
        Assert.Equal(next, closed.Json.GetProperty("openedPeriodId").GetGuid());
        Assert.Equal(["locked", "paid", "posted", "closed"], (await StagesAsync(run)).TakeLast(4).ToList());
        Assert.Equal(new PayRunStageAnswer(false, "errors.hrm.pay.run.not_finalized", "closed"), await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, null, Ct)));

        // A closed run never changes; a closed period takes no new input or installment (the service says so, the database refuses for every login).
        await RefusedAsync(TenantLogins.ReadWrite, "ck_pay_run_locked", "update hrm.pay_runs set stage_log = stage_log || '[{\"stage\":\"x\"}]'::jsonb where id = $1", run);
        var input = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = claimant, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, amount = 100m } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, input.Status);

        // An input of the next (open) period is still taken; it cannot be moved into the closed one.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = claimant, payPeriodId = next, componentId = s.Bonus.Id, amount = 100m } } }, Ct)).Status);
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await RefusedAsync(login, "ck_pay_period_closed", """
                insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, status, created_at, created_by, updated_at, updated_by, row_version)
                select gen_random_uuid(), e.company_id, $1, $2, $3, 100, g.currency_code, 'manual', 'pending', now(), e.created_by, now(), e.created_by, 1
                from hrm.employments e cross join hrm.pay_groups g where e.id = $1 and g.id = $4
                """, claimant, s.Rig.Period.Id, s.Bonus.Id, s.Rig.Group);
            await RefusedAsync(login, "ck_pay_period_closed", "update hrm.pay_inputs set pay_period_id = $2 where employment_id = $1 and pay_period_id = $3", claimant, s.Rig.Period.Id, next);
        }

        await RefusedAsync(TenantLogins.ReadWrite, "ck_pay_period_closed", """
            insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), company_id, loan_id, seq + 1, $1, principal_amount, 0, 'scheduled', now(), created_by, now(), created_by, 1 from hrm.loan_installments where loan_id = $2
            """, s.Rig.Period.Id, loan);
    }

    [Fact]
    public async Task FR_HRM_PAY_10_without_the_journal_setting_a_paid_run_closes_and_a_run_posted_first_records_its_payment()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        await EmployeeAsync(s, 50_000m);
        var run = await LockedAsync(s);
        await s.Rig.SettingAsync("hrm.pay.journal_required", false);
        Assert.Equal(new PayRunStageAnswer(true, null, "posted"), await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPostedAsync(run, Guid.CreateVersion7(), s.Rig.Admin, null, Ct)));
        Assert.Equal(new PayRunStageAnswer(true, null, "posted"), await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, null, Ct))); // stays posted
        Assert.Equal(["locked", "posted", "paid"], (await StagesAsync(run)).TakeLast(3).ToList());
        var closed = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"{Runs}/{run}/close", null, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.Equal("closed", await RunStatusAsync(run));
    }

    [Fact]
    public async Task FR_HRM_PAY_07_FR_HRM_PAY_10_an_input_added_after_the_calculation_sends_the_lock_back_and_a_period_closes_with_nothing_left_waiting()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var late = await EmployeeAsync(s, 50_000m);
        await EmployeeAsync(s, 55_000m);
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);

        // FR-XM-27 (review S1.38b finding 4): no payment line is made for a run that is not finalized.
        var e = await Assert.ThrowsAsync<PostgresException>(() => PaymentLineAsync(run, late));
        Assert.Equal("ck_pay_run_locked", e.ConstraintName);

        // An input reaches the period while the run waits for its lock (review S1.38b finding 1): the lock sends the run back so a recalculation pays it.
        await InputsAsync(s, (late, 2_500m));
        var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.pay.run.inputs_since_calculation", refused.Json.GetProperty("title").GetString());
        Assert.Equal(1, refused.Json.GetProperty("pendingInputs").GetInt32());
        Assert.Equal("calculated", await RunStatusAsync(run));
        await s.Rig.AskAsync(run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true }); // a fresh snapshot reads the new input
        await s.Rig.RunJobsAsync();
        await ApprovedAsync(s, run);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Status);
        Assert.Equal(run, await _h.ScalarAsync<Guid>("select consumed_by_run_id from hrm.pay_inputs where employment_id = $1 and pay_period_id = $2", Ct, late, s.Rig.Period.Id));

        // Paid and posted, close still waits for anything left in the period: another run of the period not finished, then an input still pending.
        Assert.False((await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, null, Ct))).Refused);
        Assert.False((await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPostedAsync(run, Guid.CreateVersion7(), s.Rig.Admin, null, Ct))).Refused);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var other = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by)
            select $1, company_id, run_no || '-B', pay_group_id, pay_period_id, 'bonus', currency_code, '[]'::jsonb, 'calculated', now(), created_by, now(), created_by from hrm.pay_runs where id = $2
            """, Ct, other, run);
        var busy = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.Equal("errors.hrm.pay.run.other_runs_open", busy.Json.GetProperty("title").GetString());
        await _h.ExecAsync("update hrm.pay_runs set status = 'cancelled' where id = $1", Ct, other);
        var stray = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, e.company_id, $2, $3, $4, 100, g.currency_code, 'manual', 'pending', now(), e.created_by, now(), e.created_by, 1
            from hrm.employments e cross join hrm.pay_groups g where e.id = $2 and g.id = $5
            """, Ct, stray, late, s.Rig.Period.Id, s.Bonus.Id, s.Rig.Group);
        var waiting = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.Equal("errors.hrm.pay.run.pending_inputs", waiting.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"/api/hrm/pay-inputs/{stray}/cancel", null, Ct)).Status);
        var closed = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);

        // The closed period takes no retroactive adjustment applied in its run (rules.yaml S1.38b).
        await RefusedAsync(TenantLogins.ReadWrite, "ck_pay_period_closed", """
            insert into hrm.retro_adjustments (id, company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, amount, currency_code, applied_in_run_id,
                                               status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), r.company_id, $2, r.id, r.pay_period_id, 'test', $3, 10, r.currency_code, r.id, 'applied', now(), r.created_by, now(), r.created_by, 1
            from hrm.pay_runs r where r.id = $1
            """, run, late, s.Bonus.Id);
    }

    [Fact]
    public async Task FR_HRM_PAY_10_a_stage_reported_in_the_callers_transaction_is_undone_with_it()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        await EmployeeAsync(s, 50_000m);
        var run = await LockedAsync(s);
        await InCustomerScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<Erp.Hrm.Infrastructure.Generated.HrmDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            var marked = await sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, s.Rig.Admin, Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx), Ct);
            Assert.Equal(new PayRunStageAnswer(true, null, "paid"), marked);
            await tx.RollbackAsync(Ct);
            return true;
        });
        Assert.Equal("locked", await RunStatusAsync(run));
        Assert.DoesNotContain("paid", await StagesAsync(run));
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Stage(PayRunRig Rig, (Guid Id, string Code) Basic, (Guid Id, string Code) Deduction, (Guid Id, string Code) Bonus, (Guid Id, string Code) LoanDeduction, Guid Structure);

    /// <summary>A company of its own with a fixed basic, a fixed deduction of 1,000, a one-time bonus and a loan deduction; account changes need nobody else.</summary>
    private async Task<Stage> StageAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var deduction = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var bonus = await rig.ComponentAsync("earning", 3, PayRunRig.Version(from, "manual"), oneTime: true);
        var loan = await rig.ComponentAsync("deduction", 4, PayRunRig.Version(from, "manual"), oneTime: true);
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (deduction.Id, 2, 1_000m, null), (bonus.Id, 3, null, null), (loan.Id, 4, null, null));
        return new Stage(rig, basic, deduction, bonus, loan, structure);
    }

    private async Task<Guid> EmployeeAsync(Stage s, decimal basic)
    {
        var start = s.Rig.Period.Start.AddDays(-400);
        var employment = await s.Rig.HireAsync(start);
        await s.Rig.PayAsync(employment, s.Structure, s.Rig.Period.Start.AddDays(-120), (s.Basic.Id, basic));
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(start),
        };
        var added = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    private async Task InputsAsync(Stage s, params (Guid Employment, decimal Amount)[] items)
    {
        var added = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay-inputs", new
        {
            items = items.Select(i => new { employmentId = i.Employment, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, amount = i.Amount }).ToArray(),
        }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
    }

    /// <summary>An active loan of the employee, paid out, with one installment due in the run's period (written as S1.41's services leave them).</summary>
    private async Task<(Guid Loan, Guid Installment)> LoanAsync(Stage s, Guid employment, decimal principal)
    {
        var type = Guid.CreateVersion7();
        var loan = Guid.CreateVersion7();
        var installment = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.loan_types (id, company_id, code, name_i18n, kind, deduction_component_id, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"Staff loan"}', 'loan', $4, true, false, now(), $5, now(), $5, 1)
            """, Ct, type, s.Rig.Company, PayRunRig.Code("LT"), s.LoanDeduction.Id, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, start_period_id, status, interest_method,
                                   created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, $5, $6, g.currency_code, 0, 1, $7, 'applied', 'none', now(), $8, now(), $8, 1 from hrm.pay_groups g where g.id = $9
            """, Ct, loan, s.Rig.Company, PayRunRig.Code("LN-"), employment, type, principal, s.Rig.Period.Id, BaselineSeed.SystemUserId, s.Rig.Group);
        await _h.ExecAsync("update hrm.loans set status = 'approved' where id = $1", Ct, loan);
        await _h.ExecAsync("update hrm.loans set status = 'active', disbursed_on = $2 where id = $1", Ct, loan, s.Rig.Period.Start.AddDays(-20));
        await _h.ExecAsync("""
            insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, created_at, created_by)
            values ($1, $2, $3, 'disbursement', $4, $5, 'test', now(), $6)
            """, Ct, Guid.CreateVersion7(), s.Rig.Company, loan, principal, s.Rig.Period.Start.AddDays(-20), BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 1, $4, $5, 0, 'scheduled', now(), $6, now(), $6, 1)
            """, Ct, installment, s.Rig.Company, loan, s.Rig.Period.Id, principal, BaselineSeed.SystemUserId);
        return (loan, installment);
    }

    /// <summary>An approved expense claim paid through payroll, its payroll input waiting for the run (written as S1.42's approval leaves them).</summary>
    private async Task<Guid> PayrollClaimAsync(Stage s, Guid employment, decimal amount)
    {
        var claim = Guid.CreateVersion7();
        var input = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.expense_claims (id, company_id, claim_no, employment_id, currency_code, total_amount, reimburse_via, status, approved_total, pay_period_id, payment_status,
                                            created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, g.currency_code, $5, 'payroll', 'approved', $5, $6, 'pending', now(), $7, now(), $7, 1 from hrm.pay_groups g where g.id = $8
            """, Ct, claim, s.Rig.Company, PayRunRig.Code("EC-"), employment, amount, s.Rig.Period.Id, BaselineSeed.SystemUserId, s.Rig.Group);
        await _h.ExecAsync("""
            insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, $5, $6, g.currency_code, 'expense_claim', $7, 'pending', now(), $8, now(), $8, 1 from hrm.pay_groups g where g.id = $9
            """, Ct, input, s.Rig.Company, employment, s.Rig.Period.Id, s.Bonus.Id, amount, claim, BaselineSeed.SystemUserId, s.Rig.Group);
        await _h.ExecAsync("update hrm.expense_claims set pay_input_id = $2 where id = $1", Ct, claim, input);
        return claim;
    }

    private async Task<Guid> PaymentLineAsync(Guid run, Guid employment)
    {
        var batch = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.payment_batches (id, company_id, pay_run_id, payment_mode, total_amount, line_count, currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, company_id, id, 'bank_transfer', 0, 1, currency_code, 'generated', now(), created_by, now(), created_by, 1 from hrm.pay_runs where id = $2
            """, Ct, batch, run);
        await _h.ExecAsync("""
            insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, r.company_id, $2, 'generated', r.id, r.pay_run_id, r.net, 'pending', now(), r.created_by, now(), r.created_by, 1 from hrm.pay_results r where r.pay_run_id = $3 and r.employment_id = $4
            """, Ct, Guid.CreateVersion7(), batch, run, employment);
        return batch;
    }

    /// <summary>The recorded reopen written by hand (status, reason and the stage entry together) is refused by the database too (rules.yaml S1.38b).</summary>
    private Task ReopenBySqlRefusedAsync(Guid run, string reason) => RefusedAsync(TenantLogins.Owner, "ck_pay_run_locked", """
        update hrm.pay_runs set status = 'calculated', reopened_reason = $2, workflow_instance_id = null,
               stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'reopened', 'reason', $2::text, 'at', now(), 'by', created_by)) where id = $1
        """, run, reason);

    private async Task GoLiveAsync(Stage s)
    {
        var live = await _h.PostAsync(s.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = s.Rig.Company, overrideReason = "test company, not fully set up" }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
    }

    private static async Task<Guid> CalculatedAsync(Stage s)
    {
        var run = await s.Rig.RunAsync();
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await s.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        return run;
    }

    /// <summary>Validated by the payroll manager of the rig, sent for review and approved by a payroll approver (who prepared nothing, FR-XM-32).</summary>
    private async Task ApprovedAsync(Stage s, Guid run)
    {
        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        await ReviewAndApproveAsync(s, run);
    }

    private async Task ReviewAndApproveAsync(Stage s, Guid run)
    {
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

    private async Task<Guid> LockedAsync(Stage s)
    {
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        return run;
    }

    private async Task<Dictionary<Guid, decimal>> LineSumsAsync(Guid run)
    {
        var rows = await _h.ScalarAsync<string>("""
            select coalesce(jsonb_object_agg(component_id, total), '{}')::text from (
              select l.component_id, sum(l.amount) as total from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 group by l.component_id) x
            """, Ct, run);
        return JsonDocument.Parse(rows).RootElement.EnumerateObject().ToDictionary(p => Guid.Parse(p.Name), p => p.Value.GetDecimal());
    }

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

    private Task<string> RunStatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    private async Task<List<string>> StagesAsync(Guid run) =>
        [.. (await _h.ScalarAsync<string[]>("select array(select e ->> 'stage' from jsonb_array_elements(stage_log) e) from hrm.pay_runs where id = $1", Ct, run))];

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
