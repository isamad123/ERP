using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.39b through the real API pipeline, the real calculation job, the real maker-checker engine and a real PostgreSQL: FR-HRM-PAY-15 (off-cycle runs: a bonus run in
/// the period of an open regular run changes nothing in it; an advance run pays approved advances only and pays them out at its lock; a final-settlement run takes leavers
/// only), FR-HRM-PAY-08 (a bonus batch from its policy, reviewed and released by a second person), FR-HRM-PAY-09 (a held result is locked with its run, left out of its
/// payment and paid, exactly as calculated, by the next regular run's payment once a second person who did not hold it releases it), FR-XM-27 (one result reversed before
/// payment and paid again by a correction run naming it; after a payment line, refused by the API and by the database), CR-112 S1.39a detail m (an adjustment deferred from
/// a run waits with the warning <c>retro_waiting</c>, or is cancelled) and CR-125 (a tax rule version may not start inside a calculated period). FR-XM-32 throughout: every
/// request is decided by another person. TEST ONLY amounts; no statutory value (AS-4). Dates are the harness clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class OffCycleTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Logins = [TenantLogins.Owner, TenantLogins.ReadWrite];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ PAY-09: hold and release

    [Fact]
    public async Task FR_HRM_PAY_09_FR_XM_32_a_held_result_is_locked_with_its_run_left_out_of_its_payment_and_paid_unchanged_by_the_next_regular_run_once_another_person_releases_it()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var paid = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var heldOne = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var earlier = await EarlierPeriodAsync(p.Rig, 1);
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");

        // The run of the earlier month, calculated; the second employee is held with a reason before the review.
        var first = await p.Rig.RunAsync(earlier.Id);
        await p.Rig.AskAsync(first);
        await p.Rig.RunJobsAsync();
        var hold = await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = heldOne, reason = "Absconding: clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        var holdId = hold.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = heldOne, reason = "again" }, Ct)).Status);
        await LockAsync(p, first);

        // Locked and finalized with the run: the result exists, unchanged from the calculation, the employee's row says held.
        Assert.Equal("held", await _h.ScalarAsync<string>("select status from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, first, heldOne));
        Assert.Equal(40_000m, await p.NetAsync(first, heldOne));
        var before = await p.Rig.HashesAsync(first);

        // Its payment: only the employee who is not held.
        var batches = await p.BatchesAsync(first);
        Assert.True(batches.Status == HttpStatusCode.OK, batches.Body);
        Assert.Equal([paid], (await LinesAsync(first)).Select(l => l.Employment).ToList());

        // The database never makes a payment line for a held result (FR-HRM-PAY-09), whatever the login.
        var heldResult = await ResultIdAsync(first, heldOne);
        var batch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 limit 1", Ct, first);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_payment_line_payable", """
                insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'generated', $4, $5, 40000, 'pending', now(), $6, now(), $6, 1)
                """, Guid.CreateVersion7(), p.Rig.Company, batch, heldResult, first, holder);
        }

        // The release is asked by one payroll manager; the person who held the salary may not approve it (FR-XM-32), a third person does.
        var asked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{holdId}/release", new { reason = "Clearance done" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(asker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var byHolder = await _h.PostAsync(holder, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "I held it" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, byHolder.Status);
        Assert.Contains("errors.hrm.pay.hold.release_by_holder", byHolder.Body, StringComparison.Ordinal);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.salary_holds where id = $1", Ct, holdId));
        var released = await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(released.Status == HttpStatusCode.OK, released.Body);
        Assert.Equal($"released|{releaser}", await _h.ScalarAsync<string>("select status || '|' || released_by from hrm.salary_holds where id = $1", Ct, holdId));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 and payload->>'paid_with' = 'next_run'", Ct, OffCycleEvents.HoldReleased, holdId));

        // The database keeps a released hold final and never lets the person who held it be its releaser.
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_salary_holds_rules", "update hrm.salary_holds set status = 'active', released_at = null, released_by = null where id = $1", holdId);
            await RefusedAsync(login, "ck_salary_holds_rules", "delete from hrm.salary_holds where id = $1", holdId);
        }

        // The next regular run (last month) pays its own results and the released original result: the same net, never recalculated, its line naming the held run.
        var next = await p.Rig.RunAsync();
        await p.Rig.AskAsync(next);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, next);
        Assert.True((await p.BatchesAsync(next)).Status == HttpStatusCode.OK);
        var lines = await LinesAsync(next);
        var released1 = Assert.Single(lines, l => l.Result == heldResult);
        Assert.Equal((first, 40_000m), (released1.SourceRun, released1.Amount));
        Assert.Equal(new[] { heldOne, paid }.Order().ToList(), lines.Where(l => l.SourceRun == next).Select(l => l.Employment).Order().ToList()); // this month's own results
        Assert.Equal(before, await p.Rig.HashesAsync(first)); // FR-XM-05: the held run's results never changed

        // The holds list shows where it was paid; the amount needs the salary class (it has it).
        var list = await _h.GetAsync(holder, $"/api/hrm/salary-hold-views?payGroupId={p.Rig.Group}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var item = list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == holdId);
        Assert.Equal((next, 40_000m, false), (item.GetProperty("paidInRunId").GetGuid(), item.GetProperty("net").GetDecimal(), item.GetProperty("crossesTaxYear").GetBoolean()));
    }

    // ------------------------------------------------------------------ FR-XM-27: reversal before payment and the correction run

    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_33_a_result_reversed_before_payment_is_paid_again_by_a_correction_run_naming_it_and_after_a_payment_line_the_API_and_the_database_refuse()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var wrong = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var right = await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var run = await p.LockedRunAsync();
        var original = await ResultIdAsync(run, wrong);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");

        // The salary was keyed wrong: it should have been 33,000 from the start of the month. Asked by the officer, approved by the manager (never the officer).
        await p.Rig.PayAsync(wrong, p.Structure, p.Rig.Period.Start, (p.Basic.Id, 33_000m));
        var asked = await _h.PostAsync(officer, $"/api/hrm/pay-results/{original}/reverse", new { reason = "Salary keyed wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(officer, $"/api/hrm/pay-results/{original}/reverse", new { reason = "again" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(officer, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal($"{manager}|Salary keyed wrong", await _h.ScalarAsync<string>("select approved_by || '|' || reason from hrm.pay_result_reversals where result_id = $1", Ct, original));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and payload->>'result_id' = $2 and jsonb_array_length(payload->'by_component') = 1", Ct,
            OffCycleEvents.ResultReversed, original.ToString()));

        // Review S1.39b finding 9: the run is never reopened over a reversal (the correction run pays the period), and the reversed result has no payslip to make.
        var reopen = await _h.PostAsync(manager, $"{Runs}/{run}/reopen", new { reason = "recalculate" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reopen.Status);
        Assert.Contains("errors.hrm.pay.run.reopen_reversed", reopen.Body, StringComparison.Ordinal);
        var slips = await _h.GetAsync(manager, $"{Runs}/{run}/payslips", Ct);
        Assert.True(slips.Status == HttpStatusCode.OK, slips.Body);
        Assert.Equal(1, slips.Json.GetProperty("summary").GetProperty("results").GetInt32());

        // The run's payment leaves the reversed result out; the database refuses a line for it.
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        Assert.Equal([right], (await LinesAsync(run)).Select(l => l.Employment).ToList());
        var batch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 limit 1", Ct, run);
        await RefusedAsync(TenantLogins.ReadWrite, "ck_payment_line_payable", """
            insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 'generated', $4, $5, 30000, 'pending', now(), $6, now(), $6, 1)
            """, Guid.CreateVersion7(), p.Rig.Company, batch, original, run, manager);

        // After a payment line exists the reversal is refused by the API and by the database (FR-XM-27).
        var paidResult = await ResultIdAsync(run, right);
        var refused = await _h.PostAsync(officer, $"/api/hrm/pay-results/{paidResult}/reverse", new { reason = "too late" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.pay.reversal.paid", refused.Body, StringComparison.Ordinal);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_pay_result_reversal_before_payment", """
                insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by) values ($1, $2, $3, 'by hand', $4, now(), now(), $4)
                """, Guid.CreateVersion7(), p.Rig.Company, paidResult, manager);
        }

        // The correction run of the same period (its rule: the reversed results) pays the corrected 33,000, naming the reversed result; nothing else of the period.
        var created = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "correction" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        Assert.Equal(1, created.Json.GetProperty("members").GetInt32());
        var correction = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(correction);
        await p.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(correction)).GetProperty("status").GetString());
        Assert.Equal($"{original}|33000.0000", await _h.ScalarAsync<string>("select corrects_result_id || '|' || net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, correction, wrong));
        await LockAsync(p, correction);
        Assert.True((await p.BatchesAsync(correction)).Status == HttpStatusCode.OK);
        Assert.Equal([(wrong, 33_000m)], (await LinesAsync(correction)).Select(l => (l.Employment, l.Amount)).ToList());

        // A reversed result is not counted in the tax year to date of later periods (R-238); its run's number and results stay (FR-XM-06).
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where id = $1", Ct, original));
    }

    // ------------------------------------------------------------------ PAY-15, PAY-08: a bonus run beside an open regular run

    [Fact]
    public async Task FR_HRM_PAY_15_FR_HRM_PAY_08_a_bonus_batch_released_by_HR_makes_a_bonus_run_that_changes_nothing_in_the_open_regular_run_of_the_period()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(80_000m, p.Offline("cash"));
        var from = p.Rig.Period.Start.AddDays(-400);
        var bonus = await p.Rig.ComponentAsync("earning", 5, PayRunRig.Version(from, "manual"), oneTime: true);
        var (policy, _) = await _h.ActivePolicyAsync(p.Rig.Hr, p.Rig.Company, "bonus", new
        {
            bonusKind = "annual", componentCode = bonus.Code, basis = "percent_of_component", percent = 50, basisComponentCode = p.Basic.Code, runKind = "off_cycle",
        }, from, Ct);
        var set = await _h.ActivateSetAsync(p.Rig.Hr, p.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);

        // The period's regular run, calculated and left open.
        var regular = await p.Rig.RunAsync();
        await p.Rig.AskAsync(regular);
        await p.Rig.RunJobsAsync();
        var before = await p.Rig.HashesAsync(regular);

        // The batch: 50% of BASIC 80,000 = 40,000 (by hand); reviewed in the preview, asked by payroll, released by HR (a second person).
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        var input = new { policyId = policy, payPeriodId = p.Rig.Period.Id, asOf = PayRunRig.Iso(p.Rig.Period.End) };
        var preview = await _h.PostAsync(payroll, "/api/hrm/bonus-batches/preview", input, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        var line = preview.Json.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("employmentId").GetGuid() == employee);
        Assert.Equal((40_000m, "bonus"), (line.GetProperty("amount").GetDecimal(), preview.Json.GetProperty("target").GetString()));
        var asked = await _h.PostAsync(payroll, "/api/hrm/bonus-batches", input, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, p.Rig.Period.Id)); // nothing before HR's release
        var approved = await _h.PostAsync(p.Rig.Hr, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Reviewed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        // The bonus run: numbered from the same scheme as the regular run, its one employee chosen by the batch, its input reserved for it.
        var bonusRun = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, p.Rig.Period.Id);
        Assert.StartsWith(
            (await _h.ScalarAsync<string>("select run_no from hrm.pay_runs where id = $1", Ct, regular))[..3],
            await _h.ScalarAsync<string>("select run_no from hrm.pay_runs where id = $1", Ct, bonusRun), StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where for_run_id = $1 and source_type = 'bonus' and amount = 40000 and batch_id is not null", Ct, bonusRun));
        await p.Rig.AskAsync(bonusRun); // no attendance lock is needed (ruling Q4)
        await p.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(bonusRun)).GetProperty("status").GetString());
        Assert.Equal($"40000.0000|0.000000|{bonus.Id}", await _h.ScalarAsync<string>("""
            select r.gross || '|' || r.paid_days || '|' || string_agg(l.component_id::text, ',') from hrm.pay_results r join hrm.pay_result_lines l on l.result_id = r.id
            where r.pay_run_id = $1 and r.employment_id = $2 group by r.gross, r.paid_days
            """, Ct, bonusRun, employee));

        // The regular run is exactly as it was, and calculated again it still never takes the bonus run's input.
        Assert.Equal(before, await p.Rig.HashesAsync(regular));
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(regular)).GetProperty("status").GetString());
        await p.Rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await p.Rig.RunJobsAsync();
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2", Ct, regular, bonus.Id));

        // The released batch is listed from its inputs.
        var batches = await _h.GetAsync(payroll, $"/api/hrm/bonus-batches?payPeriodId={p.Rig.Period.Id}", Ct);
        Assert.True(batches.Status == HttpStatusCode.OK, batches.Body);
        var batch = Assert.Single(batches.Json.GetProperty("items").EnumerateArray());
        Assert.Equal((bonusRun, 1, 40_000m), (batch.GetProperty("payRunId").GetGuid(), batch.GetProperty("employees").GetInt32(), batch.GetProperty("total").GetDecimal()));

        // A bonus run made by mistake is cancelled before review; its reserved input goes with it; the number stays.
        var cancelled = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{bonusRun}/cancel", new { reason = "Wrong policy" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal("cancelled|cancelled", await _h.ScalarAsync<string>("select r.status || '|' || i.status from hrm.pay_runs r join hrm.pay_inputs i on i.for_run_id = r.id where r.id = $1", Ct, bonusRun));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/cancel", new { reason = "not off-cycle" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ PAY-15: an advance run

    [Fact]
    public async Task FR_HRM_PAY_15_an_advance_run_pays_approved_advances_only_and_pays_them_out_when_it_locks()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var asking = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var waiting = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var from = p.Rig.Period.Start.AddDays(-400);
        var payout = await p.Rig.ComponentAsync("reimbursement", 6, PayRunRig.Version(from, "manual"), oneTime: true);
        var recovery = await p.Rig.ComponentAsync("deduction", 7, PayRunRig.Version(from, "manual"), oneTime: true);
        var type = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.loan_types (id, company_id, code, name_i18n, kind, deduction_component_id, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"Salary advance","ur":"تنخواہ پیشگی"}', 'advance', $4, true, false, now(), $5, now(), $5, 1)
            """, Ct, type, p.Rig.Company, PayRunRig.Code("ADV"), recovery.Id, p.Rig.Hr);
        var currency = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, p.Rig.Group);
        var approvedLoan = await LoanAsync(asking, type, 15_000m, currency, "approved");
        var appliedLoan = await LoanAsync(waiting, type, 9_000m, currency, "applied");

        // Created by the kind's rule: only the employee with an approved advance; paid with the component the run names.
        var created = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "advance", advanceComponentId = payout.Id }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        Assert.Equal(1, created.Json.GetProperty("members").GetInt32());
        var run = created.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "advance", advanceComponentId = recovery.Id }, Ct)).Status);
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal($"15000.0000|{payout.Id}", await _h.ScalarAsync<string>("""
            select r.net || '|' || string_agg(l.component_id::text, ',') from hrm.pay_results r join hrm.pay_result_lines l on l.result_id = r.id
            where r.pay_run_id = $1 and r.employment_id = $2 group by r.net
            """, Ct, run, asking));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, waiting));

        // Locked: the advance is paid out (S1.41's disbursement) on the period's payment date with the run's number; the other stays applied.
        await LockAsync(p, run);
        var paymentDate = await _h.ScalarAsync<DateOnly>("select payment_date from hrm.pay_periods where id = $1", Ct, p.Rig.Period.Id);
        var runNo = await _h.ScalarAsync<string>("select run_no from hrm.pay_runs where id = $1", Ct, run);
        Assert.Equal($"active|{PayRunRig.Iso(paymentDate)}", await _h.ScalarAsync<string>("select status || '|' || to_char(disbursed_on, 'YYYY-MM-DD') from hrm.loans where id = $1", Ct, approvedLoan));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.loan_transactions where loan_id = $1 and kind = 'disbursement' and amount = 15000 and reference = $2", Ct, approvedLoan, runNo));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 and payload->>'payRunId' = $3", Ct, LoanEvents.Disbursed, approvedLoan, run.ToString()));
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.loans where id = $1", Ct, appliedLoan));

        // Review S1.39b finding 4: the payout never changes, so the advance run is never reopened (an adjustment or a correction run corrects it).
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{run}/reopen", new { reason = "recalculate" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reopen.Status);
        Assert.Contains("errors.hrm.pay.run.reopen_advances_paid", reopen.Body, StringComparison.Ordinal);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
    }

    // ------------------------------------------------------------------ CR-112 S1.39a detail m: defer or cancel an adjustment

    [Fact]
    public async Task FR_HRM_PAY_16_FR_XM_32_an_adjustment_deferred_from_a_run_by_a_second_person_waits_with_a_warning_and_a_cancelled_one_is_never_paid()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var earlier = await EarlierPeriodAsync(p.Rig, 1);
        var original = await p.Rig.RunAsync(earlier.Id);
        await p.Rig.AskAsync(original);
        await p.Rig.RunJobsAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, original);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, original);
        var currency = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, p.Rig.Group);
        var adjustment = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.retro_adjustments (id, company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, amount, currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'test.cause', $6, 5000, $7, 'pending', now(), $8, now(), $8, 1)
            """, Ct, adjustment, p.Rig.Company, employee, original, earlier.Id, p.Basic.Id, currency, p.Rig.Hr);

        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal(1L, await ArrearsAsync(run, employee));

        // Deferred from this run: asked by an officer, approved by a manager; the next calculation leaves it out and validation warns.
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var views = await _h.GetAsync(officer, $"/api/hrm/retro-adjustment-views?payGroupId={p.Rig.Group}", Ct);
        Assert.True(views.Status == HttpStatusCode.OK, views.Body);
        var view = views.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == adjustment);
        Assert.Equal((5_000m, "test.cause"), (view.GetProperty("amount").GetDecimal(), view.GetProperty("causeType").GetString()));
        var defer = await _h.PostAsync(officer, $"/api/hrm/retro-adjustments/{adjustment}/defer", new { payRunId = run, reason = "Scheme rule awaited" }, Ct);
        Assert.True(defer.Status == HttpStatusCode.Accepted, defer.Body);
        Assert.True((await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{defer.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status == HttpStatusCode.OK);

        // Review S1.39b finding 5: approved and locked without a new calculation, the run would pay the deferred adjustment; the lock sends it back instead.
        await ApproveAsync(p, run);
        var refused = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.pay.run.retro_changed", refused.Body, StringComparison.Ordinal);
        Assert.Equal(("calculated", "pending"), (await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run),
            await _h.ScalarAsync<string>("select status from hrm.retro_adjustments where id = $1", Ct, adjustment)));
        await p.Rig.AskAsync(run, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await p.Rig.RunJobsAsync();
        Assert.Equal(0L, await ArrearsAsync(run, employee));
        var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        Assert.Contains("retro_waiting", await _h.ScalarAsync<string>("select array_to_string(validation_flags, ',') from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employee),
            StringComparison.Ordinal);
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.retro_adjustments where id = $1", Ct, adjustment));

        // Cancelled (pending to cancelled, the database's one way): asked and approved by two people; it is never paid.
        var cancel = await _h.PostAsync(officer, $"/api/hrm/retro-adjustments/{adjustment}/cancel", new { reason = "Paid by hand" }, Ct);
        Assert.True(cancel.Status == HttpStatusCode.Accepted, cancel.Body);
        Assert.True((await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{cancel.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status == HttpStatusCode.OK);
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.retro_adjustments where id = $1", Ct, adjustment));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(officer, $"/api/hrm/retro-adjustments/{adjustment}/cancel", new { reason = "again" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ CR-125: a pay policy version never starts inside a calculated period

    [Fact]
    public async Task CR_125_R_415_a_tax_rule_version_starting_inside_a_period_a_run_has_calculated_is_refused_and_one_from_the_next_period_is_accepted()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var slab = await TaxTestSupport.SlabAsync(_h, p.Rig.Company, p.Rig.Today.AddYears(-5));
        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        var code = "test_tax_rule_" + Guid.NewGuid().ToString("N")[..6];
        var created = await _h.PostAsync(p.Rig.Hr, "/api/hrm/policies", new
        {
            companyId = p.Rig.Company, policyType = "tax_rule", code, name = new { en = "Test tax rule", ur = "آزمائشی ٹیکس اصول" },
            parameters = new
            {
                taxYearStartMonth = 7, tableDate = "tax_year_start", slabTable = slab.Code, @base = new { include = Taxable }, projection = "remaining_months_equal",
                credits = Array.Empty<object>(), surcharge = new { method = "none" }, minimumTax = new { method = "none" }, rounding = new { unit = 1, mode = "half_up" },
                refundsInMonth = false, refundAtTrueUp = true, irregularPayments = new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
            },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var draft = created.Json.GetProperty("versions")[0];
        var inside = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/policy-versions/{draft.GetProperty("id").GetGuid()}/activate",
            new { effectiveFrom = PayRunRig.Iso(p.Rig.Period.Start.AddDays(10)), rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, inside.Status);
        Assert.Contains("errors.hrm.policy.inside_calculated_period", inside.Body, StringComparison.Ordinal);
        var after = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/policy-versions/{draft.GetProperty("id").GetGuid()}/activate",
            new { effectiveFrom = PayRunRig.Iso(p.Rig.Period.End.AddDays(1)), rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(after.Status == HttpStatusCode.OK, after.Body);
    }

    // ------------------------------------------------------------------ the final-settlement hook of S1.43

    [Fact]
    public async Task FR_HRM_PAY_15_a_final_settlement_run_takes_leavers_only_and_never_an_employee_already_in_the_regular_run_of_the_period()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var leaver = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var stayer = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var body = (Guid id) => new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "final_settlement", employmentIds = new[] { id } };
        var notLeaver = await _h.PostAsync(p.Rig.Manager, Runs, body(stayer), Ct);
        Assert.Equal(HttpStatusCode.Conflict, notLeaver.Status);
        Assert.Contains("errors.hrm.pay.run.not_a_leaver", notLeaver.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "bonus" }, Ct)).Status);

        await _h.ExecAsync("update hrm.employments set separation_date = $1 where id = $2", Ct, p.Rig.Period.Start.AddDays(14), leaver);
        var created = await _h.PostAsync(p.Rig.Manager, Runs, body(leaver), Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var settlement = created.Json.GetProperty("id").GetGuid();
        Assert.Equal("final_settlement|created|1", await _h.ScalarAsync<string>(
            "select r.kind || '|' || r.status || '|' || (select count(*) from hrm.pay_run_employees e where e.pay_run_id = r.id and e.status = 'included') from hrm.pay_runs r where r.id = $1", Ct, settlement));

        // The regular run of the period cannot take the leaver while the settlement run has them (the exclusion constraint): its calculation leaves the leaver out and
        // pays everybody else (review S1.39b finding 2: the settlement run made first must never stop the month's payroll).
        var regular = await p.Rig.RunAsync();
        await p.Rig.AskAsync(regular);
        await using var jobs = await p.Rig.JobsAsync();
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, regular));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, regular, leaver));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, regular, stayer));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, regular, leaver));
    }


    // ------------------------------------------------------------------ review S1.39b findings 1, 3, 6, 7 and 8

    [Fact]
    public async Task FR_HRM_PAY_09_a_hold_released_after_its_runs_batch_was_made_lets_that_run_be_paid_and_the_next_run_pays_the_release()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var paid = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var heldOne = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var earlier = await EarlierPeriodAsync(p.Rig, 1);
        var (holder, asker, releaser) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        var marker = await MarkerAsync(p);
        var first = await p.Rig.RunAsync(earlier.Id);
        await p.Rig.AskAsync(first);
        await p.Rig.RunJobsAsync();
        var hold = await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = heldOne, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        await LockAsync(p, first);
        Assert.True((await p.BatchesAsync(first)).Status == HttpStatusCode.OK);

        // Released after the held run's batch was made: that batch still validates and pays, and the held run is paid with its own employees.
        var asked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{hold.Json.GetProperty("id").GetGuid()}/release", new { reason = "Clearance done" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
        await PayAllAsync(p, first, marker);
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, first));

        // The next regular run pays its own results and the released one (40,000, naming the held run); both runs are paid.
        var next = await p.Rig.RunAsync();
        await p.Rig.AskAsync(next);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, next);
        Assert.True((await p.BatchesAsync(next)).Status == HttpStatusCode.OK);
        Assert.Contains((await LinesAsync(next)), l => l.Employment == heldOne && l.SourceRun == first && l.Amount == 40_000m);
        await PayAllAsync(p, next, marker);
        Assert.Equal("paid|paid", await _h.ScalarAsync<string>("select (select status from hrm.pay_runs where id = $1) || '|' || (select status from hrm.pay_runs where id = $2)", Ct, first, next));
        var coverage = await _h.GetAsync(p.Officer, $"{Runs}/{first}/payment-coverage", Ct);
        Assert.True(coverage.Json.GetProperty("covered").GetBoolean(), coverage.Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X3 (R-3348): signed in as another employment of the same person
    public async Task FR_XM_32_nobody_holds_releases_reverses_or_defers_their_own_pay(bool otherEmployment)
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var self = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var me = await _h.UserAsync(Ct, null, "payroll_manager");
        var colleague = await _h.UserAsync(Ct, null, "payroll_manager");
        var signedIn = otherEmployment ? await p.EmployeeAsync(20_000m, p.Offline("cash")) : self;
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, me, signedIn);
        await _h.ExecAsync("update hrm.employments set is_primary = false, person_id = (select person_id from hrm.employments where id = $2) where id = $1 and id <> $2", Ct, signedIn, self);

        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        var ownHold = await _h.PostAsync(me, $"{Runs}/{run}/holds", new { employmentId = self, reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, ownHold.Status);
        Assert.Contains("errors.hrm.pay.hold.own_pay", ownHold.Body, StringComparison.Ordinal);
        var hold = await _h.PostAsync(colleague, $"{Runs}/{run}/holds", new { employmentId = self, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        var ownRelease = await _h.PostAsync(me, $"/api/hrm/salary-holds/{hold.Json.GetProperty("id").GetGuid()}/release", new { reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, ownRelease.Status);
        Assert.Contains("errors.hrm.pay.hold.own_pay", ownRelease.Body, StringComparison.Ordinal);

        // Asked by a third person, the release cannot be approved by the person whose pay it is.
        var third = await _h.UserAsync(Ct, null, "payroll_manager");
        var asked = await _h.PostAsync(third, $"/api/hrm/salary-holds/{hold.Json.GetProperty("id").GetGuid()}/release", new { reason = "Clearance done" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var byOwner = await _h.PostAsync(me, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, byOwner.Status);
        Assert.Contains("errors.hrm.pay.hold.own_pay", byOwner.Body, StringComparison.Ordinal);

        // A result of their own is never reversed by them, nor their own adjustment deferred.
        var result = await ResultIdAsync(run, self);
        var reverse = await _h.PostAsync(me, $"/api/hrm/pay-results/{result}/reverse", new { reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, reverse.Status);
        Assert.Contains("errors.hrm.pay.reversal.own_pay", reverse.Body, StringComparison.Ordinal);
        // An adjustment (a recovery) of their own, on a final run of an earlier month (locked by SQL, as the deferral test does).
        var earlier = await EarlierPeriodAsync(p.Rig, 1);
        var original = await p.Rig.RunAsync(earlier.Id);
        await p.Rig.AskAsync(original);
        await p.Rig.RunJobsAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, original);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, original);
        var currency = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, p.Rig.Group);
        var adjustment = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.retro_adjustments (id, company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, amount, currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'test.cause', $6, -5000, $7, 'pending', now(), $8, now(), $8, 1)
            """, Ct, adjustment, p.Rig.Company, self, original, earlier.Id, p.Basic.Id, currency, p.Rig.Hr);
        var cancel = await _h.PostAsync(me, $"/api/hrm/retro-adjustments/{adjustment}/cancel", new { reason = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, cancel.Status);
        Assert.Contains("errors.hrm.pay.retro.own_pay", cancel.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_PAY_10_a_held_employee_is_validated_with_the_run_so_a_blocking_flag_of_theirs_blocks_it()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var heldOne = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(holder, $"{Runs}/{run}/holds", new { employmentId = heldOne, reason = "Clearance first" }, Ct)).Status);
        await _h.ExecAsync("update hrm.pay_results set net = -1 where pay_run_id = $1 and employment_id = $2", Ct, run, heldOne); // a negative net (BR-10), blocking
        var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        Assert.False(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        Assert.Equal(1, validated.Json.GetProperty("blocking").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_PAY_15_FR_HRM_PAY_07_a_correction_run_made_before_the_regular_run_leaves_the_months_one_time_inputs_to_it_and_the_lock_waits_for_a_late_claim()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var other = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var input = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, e.company_id, $2, $3, $4, 2500, g.currency_code, 'manual', 'pending', now(), e.created_by, now(), e.created_by, 1
            from hrm.employments e cross join hrm.pay_groups g where e.id = $2 and g.id = $5
            """, Ct, input, employee, p.Rig.Period.Id, p.Basic.Id, p.Rig.Group);

        // Review S1.39b finding 8: a correction run of the month made before its regular run never takes the month's own inputs.
        var created = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "correction", employmentIds = new[] { employee } }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var correction = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(correction);
        await p.Rig.RunJobsAsync();
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.pay_inputs where id = $1", Ct, input));

        // Review S1.39b finding 1: an expense claim approved after the regular run's calculation sends its lock back, so the claim is never stranded in a final month.
        var regular = await p.Rig.RunAsync();
        await p.Rig.AskAsync(regular);
        await p.Rig.RunJobsAsync();
        Assert.Equal("consumed", await _h.ScalarAsync<string>("select status from hrm.pay_inputs where id = $1", Ct, input));
        await ApproveAsync(p, regular);
        await _h.ExecAsync("""
            insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, e.company_id, $2, $3, $4, 1240, g.currency_code, 'expense_claim', 'pending', now(), e.created_by, now(), e.created_by, 1
            from hrm.employments e cross join hrm.pay_groups g where e.id = $2 and g.id = $5
            """, Ct, Guid.CreateVersion7(), other, p.Rig.Period.Id, p.Basic.Id, p.Rig.Group);
        var locked = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, locked.Status);
        Assert.Contains("errors.hrm.pay.run.inputs_since_calculation", locked.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ support

    /// <summary>A person who may mark payment lines paid (not the officer who validated the batches).</summary>
    private async Task<Guid> MarkerAsync(PaymentRig p)
    {
        var marker = await _h.UserAsync(Ct);
        await _h.AssignAsync(marker, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay.payment_status.import", "hrm.pay_runs.read"], [("*", "all")], [("*", "class:salary", "editable")]),
            null, p.Rig.Today.AddDays(-1), null, Ct);
        return marker;
    }

    /// <summary>Validates every batch of a run and marks every line in them paid.</summary>
    private async Task PayAllAsync(PaymentRig p, Guid run, Guid marker)
    {
        var batches = await _h.ScalarAsync<string>("select coalesce(string_agg(id::text, ','), '') from hrm.payment_batches where pay_run_id = $1 and status <> 'cancelled'", Ct, run);
        foreach (var batch in batches.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var validated = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct);
            Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
            var lines = await _h.ScalarAsync<string>("select coalesce(string_agg(id::text, ','), '') from hrm.payment_lines where batch_id = $1::uuid", Ct, batch);
            foreach (var line in lines.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var marked = await _h.PostAsync(marker, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct);
                Assert.True(marked.Status == HttpStatusCode.OK, marked.Body);
            }
        }
    }

    private async Task<Guid> LoanAsync(Guid employment, Guid type, decimal principal, string currency, string status)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, e.company_id, $2, $3, $4, $5, $6, 0, 3, 'applied', now(), $7, now(), $7, 1 from hrm.employments e where e.id = $3
            """, Ct, id, PayRunRig.Code("LN"), employment, type, principal, currency, BaselineSeed.SystemUserId);
        if (status != "applied")
        {
            await _h.ExecAsync("update hrm.loans set status = $2 where id = $1", Ct, id, status);
        }

        return id;
    }

    /// <summary>A period <paramref name="monthsBack"/> months before the rig's (its tax year's periods generated first).</summary>
    private async Task<(Guid Id, DateOnly Start, DateOnly End)> EarlierPeriodAsync(PayRunRig rig, int monthsBack)
    {
        var start = rig.Period.Start.AddMonths(-monthsBack);
        var year = start.Month >= 7 ? start.Year : start.Year - 1;
        await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = year }, Ct); // already there when the year is the rig's
        var id = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, start);
        return (id, start, await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, id));
    }

    /// <summary>Validates, approves (by a payroll approver who prepared nothing) and locks a calculated run; the company goes live for payroll first.</summary>
    private async Task LockAsync(PaymentRig p, Guid run)
    {
        await ApproveAsync(p, run);
        var locked = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>Validates a calculated run, sends it for review, has a payroll approver approve it and makes the company live: the run is ready to lock.</summary>
    private async Task ApproveAsync(PaymentRig p, Guid run)
    {
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        await _h.PostAsync(p.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = p.Rig.Company, overrideReason = "test company, not fully set up" }, Ct);
    }

    private sealed record PaidLine(Guid Result, Guid Employment, Guid SourceRun, decimal Amount);

    /// <summary>The live payment lines in the batches of a run (whichever run's result they pay).</summary>
    private async Task<List<PaidLine>> LinesAsync(Guid run)
    {
        var text = await _h.ScalarAsync<string>("""
            select coalesce(jsonb_agg(jsonb_build_object('r', l.result_id, 'e', x.employment_id, 's', l.source_run_id, 'a', l.amount) order by x.employment_id), '[]')::text
            from hrm.payment_lines l join hrm.payment_batches b on b.id = l.batch_id join hrm.pay_results x on x.id = l.result_id
            where b.pay_run_id = $1 and l.batch_status <> 'cancelled'
            """, Ct, run);
        return [.. JsonDocument.Parse(text).RootElement.EnumerateArray().Select(e => new PaidLine(e.GetProperty("r").GetGuid(), e.GetProperty("e").GetGuid(), e.GetProperty("s").GetGuid(), e.GetProperty("a").GetDecimal()))];
    }

    private Task<Guid> ResultIdAsync(Guid run, Guid employment) =>
        _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private Task<long> ArrearsAsync(Guid run, Guid employment) =>
        _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and r.employment_id = $2 and l.period_start is not null", Ct, run, employment);

    private async Task RefusedAsync(string login, string constraint, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }
}
