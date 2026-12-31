using System.Net;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.62b through the real API pipeline, the real calculation job, the real maker-checker engine and a real PostgreSQL: the off-cycle kinds that pay what was decided
/// elsewhere (R-179, R-385, CR-124). <c>expense_payment</c>: approved claims routed <c>payment_batch</c> become a run's results, paid by its batches, each claim answered as its
/// line is paid or fails (FR-HRM-EXP-06), never in two runs, released again when the run is cancelled. <c>held_release</c>: a salary held in a locked run and released for a
/// separate run is paid exactly as calculated (one pass-through line, no tax, no contribution), once: the database refuses a second line, a reservation of a paid result and a
/// reversal. FR-XM-27's rule that a payment line needs a finalized run is untouched (its own tests stay as they were; here it refuses an unlocked expense run too). FR-XM-32:
/// nobody makes or approves the run that pays their own claim or salary. TEST ONLY amounts; no statutory value (AS-4). Dates are the harness clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class PaymentRunTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;

    /// <summary>The recorded reopen as the database lets it through by itself (FR-HRM-PAY-14): to calculated, with its reason as the newest stage of the log.</summary>
    private const string ReopenSql = """
        update hrm.pay_runs set status = 'calculated', reopened_reason = 'by hand', workflow_instance_id = null,
            stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'reopened', 'reason', 'by hand')) where id = $1
        """;
    private static readonly string[] Logins = [TenantLogins.Owner, TenantLogins.ReadWrite];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ expense_payment (Build item 9)

    [Fact]
    public async Task FR_HRM_EXP_06_FR_XM_27_S162b_approved_claims_routed_payment_batch_are_paid_by_an_expense_payment_run_and_each_claim_hears_its_payment()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var banked = await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var cash = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var reimbursement = await ReimbursementComponentAsync(p);
        var category = await CategoryAsync(p, reimbursement);
        var a1 = await ApprovedClaimAsync(p, banked, category, 100.50m);
        var a2 = await ApprovedClaimAsync(p, banked, category, 200m);
        var b1 = await ApprovedClaimAsync(p, cash, category, 300m);
        var payroll = await ApprovedClaimAsync(p, cash, category, 77m, via: "payroll"); // not this route: never listed
        var payer = await _h.UserAsync(Ct, null, "payroll_manager"); // makes runs and pays claims (hrm.pay.expense_payment.create)

        // The waiting list: the three claims of the route, with their amounts (the payroll manager has the salary class).
        var waiting = await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct);
        Assert.True(waiting.Status == HttpStatusCode.OK, waiting.Body);
        var listed = waiting.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("claimId").GetGuid(), i => i.GetProperty("approvedTotal").GetDecimal());
        Assert.Equal(new Dictionary<Guid, decimal> { [a1] = 100.50m, [a2] = 200m, [b1] = 300m }, listed);
        Assert.DoesNotContain(payroll, listed.Keys);

        // The run: its members are the claims' employees; each claim is reserved for it with an input per reimbursement component (for_run_id).
        var created = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { a1, a2, b1 } }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        Assert.Equal(2, created.Json.GetProperty("members").GetInt32());
        var run = created.Json.GetProperty("id").GetGuid();
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.expense_claims where payment_run_id = $1", Ct, run));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where for_run_id = $1 and source_type = 'expense_claim' and status = 'pending'", Ct, run));

        // A claim is never in two runs: the API refuses it, and the database refuses moving it or a second live input of it.
        var twice = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { a1 } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, twice.Status);
        Assert.Contains("errors.hrm.pay.run.claim_not_waiting", twice.Body, StringComparison.Ordinal);
        var regular = await p.Rig.RunAsync();
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_expense_claims_payment_run", "update hrm.expense_claims set payment_run_id = $2 where id = $1", a1, regular);
            await RefusedAsync(login, "uq_pay_inputs_source_type_source_id_component_id", """
                insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, employment_id, pay_period_id, component_id, 1, currency_code, source_type, source_id, 'pending', now(), created_by, now(), created_by, 1 from hrm.pay_inputs where source_id = $2 limit 1
                """, Guid.CreateVersion7(), a1);
        }

        // The period's regular run never takes the reserved inputs; the expense run pays exactly them (inputs only: no salary).
        await p.Rig.AskAsync(regular);
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal(50_000m, await p.NetAsync(regular, banked));
        Assert.Equal(40_000m, await p.NetAsync(regular, cash));
        Assert.Equal(300.50m, await p.NetAsync(run, banked));
        Assert.Equal(300m, await p.NetAsync(run, cash));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id <> $2", Ct, run, reimbursement.Id));

        // Lock (validate, approve by a payroll approver, lock): the finalized event names the kind, so the journal books the facts as expense reimbursements.
        await LockAsync(p, run);
        Assert.Equal(PayRunKinds.ExpensePayment, await _h.ScalarAsync<string>("select payload->>'kind' from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, PayRunEvents.Finalized, run));

        // Locked and not yet paid: a result of the run is still never reversed (a mistake before payment is a reopen of the run).
        var lockedResult = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, cash);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_pay_result_reversal_released", """
                insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by) values ($1, $2, $3, 'by hand', $4, now(), now(), $4)
                """, Guid.CreateVersion7(), p.Rig.Company, lockedResult, p.Rig.Manager);
        }

        // Its batches: a bank line for the first employee (both claims, one result) and a cash line for the second; the same payment machinery as salaries.
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        var bankBatch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 and payment_mode = 'bank_transfer'", Ct, run);
        var cashBatch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 and payment_mode = 'cash'", Ct, run);

        // FR-XM-27 unchanged: no payment line for a result of a run that is not finalized (here the period's open regular run), whatever the login.
        var unlocked = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, regular, cash);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_pay_run_locked", """
                insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'generated', $4, $5, 300, 'pending', now(), $6, now(), $6, 1)
                """, Guid.CreateVersion7(), p.Rig.Company, cashBatch, unlocked, regular, p.Rig.Manager);
        }

        // The cash line is paid by hand: its claim is reimbursed at once, naming the line.
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{cashBatch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var cashLine = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, cashBatch);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{cashLine}/mark", new { status = "paid", reference = "CASH-1" }, Ct)).Status);
        Assert.Equal($"reimbursed|paid|{cashLine}", await _h.ScalarAsync<string>("select status || '|' || payment_status || '|' || payment_line_id from hrm.expense_claims where id = $1", Ct, b1));

        // The bank's reply fails the bank line: both claims hear it (approved, failed); the failed queue pays it again and the repayment's reply pays them.
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bankBatch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bankBatch}/download", null, Ct)).Status);
        var reference = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, bankBatch);
        var failed = await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{bankBatch}/status-import", new { content = $"reference,status,bank_reference,reason,date\n{reference},failed,,Account closed,\n", fileName = "reply.csv" }, Ct);
        Assert.True(failed.Status == HttpStatusCode.OK, failed.Body);
        Assert.Equal("approved|failed", await _h.ScalarAsync<string>("select status || '|' || payment_status from hrm.expense_claims where id = $1", Ct, a1));
        Assert.Equal("approved|failed", await _h.ScalarAsync<string>("select status || '|' || payment_status from hrm.expense_claims where id = $1", Ct, a2));
        var reissued = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bankBatch}/reissue", new { sameAccountReason = "The account was opened again" }, Ct); // the same account needs a reason (G23)
        Assert.True(reissued.Status == HttpStatusCode.OK, reissued.Body);
        var repayment = reissued.Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{repayment}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{repayment}/download", null, Ct)).Status);
        var again = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, repayment);
        var paid = await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{repayment}/status-import", new { content = $"reference,status,bank_reference,reason,date\n{again},paid,BK-7,,{PayRunRig.Iso(p.Rig.Today)}\n", fileName = "reply.csv" }, Ct);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);

        // Every line is paid: the claims are reimbursed with the bank's reference and the run is paid.
        Assert.True(paid.Json.GetProperty("runPaid").GetBoolean(), paid.Body);
        Assert.Equal("reimbursed|paid|BK-7", await _h.ScalarAsync<string>("select status || '|' || payment_status || '|' || payment_reference from hrm.expense_claims where id = $1", Ct, a1));
        Assert.Equal("reimbursed|paid|BK-7", await _h.ScalarAsync<string>("select status || '|' || payment_status || '|' || payment_reference from hrm.expense_claims where id = $1", Ct, a2));
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
    }

    [Fact]
    public async Task G23_R_3802_FR_HRM_EXP_06_a_claim_is_not_called_paid_while_part_of_its_payment_waits_in_a_cancelled_repayment()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var person = await p.EmployeeAsync(50_000m, p.Bank_(1, "amount", 100m), new { action = "add", paymentMode = "cash", splitKind = "remainder", priority = 2, validFrom = PayRunRig.Iso(p.Rig.Period.Start.AddDays(-400)) });
        var claim = await ApprovedClaimAsync(p, person, await CategoryAsync(p, await ReimbursementComponentAsync(p)), 300m);
        var created = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { claim } }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, run);
        var made = await p.BatchesAsync(run);
        var (bank, cash) = (PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid(), PaymentRig.Item(made, "cash").GetProperty("id").GetGuid());
        async Task<string> StateAsync() => await _h.ScalarAsync<string>("select status || '|' || payment_status from hrm.expense_claims where id = $1", Ct, claim);

        // The bank refuses its part; the repayment is made and cancelled; then the cash part is handed over.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bank}/download", null, Ct)).Status);
        var reference = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, bank);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{bank}/status-import", new { content = $"reference,status,reason\n{reference},failed,Account closed\n" }, Ct)).Status);
        async Task<Guid> AgainAsync(Guid from) => (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{from}/reissue", new { sameAccountReason = "x" }, Ct)).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        var mistaken = await AgainAsync(bank);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{mistaken}/cancel", new { reason = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{cash}/validate", null, Ct)).Status);
        var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, cash);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct)).Status);
        Assert.Equal("approved|failed", await StateAsync()); // 100 are still owed

        var last = await AgainAsync(mistaken);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{last}/download", null, Ct)).Status);
        reference = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, last);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{last}/status-import", new { content = $"reference,status\n{reference},paid\n" }, Ct)).Status);
        Assert.Equal("reimbursed|paid", await StateAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_EXP_06_S162b_an_expense_payment_run_cancelled_before_review_lets_its_claims_go_for_another_run_and_nobody_pays_their_own_claim(bool elsewhere)
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var category = await CategoryAsync(p, await ReimbursementComponentAsync(p));
        var claim = await ApprovedClaimAsync(p, employee, category, 120m);
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");

        var created = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment }, Ct); // the rule: every waiting claim
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal(120m, await p.NetAsync(run, employee));

        // Cancelled before its review: the results go, the claim waits again with its reserved input cancelled, and a new run takes it.
        var cancelled = await _h.PostAsync(payer, $"{Runs}/{run}/cancel", new { reason = "made by mistake" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.True(await _h.ScalarAsync<bool>("select payment_run_id is null from hrm.expense_claims where id = $1", Ct, claim));
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select string_agg(distinct status, ',') from hrm.pay_inputs where source_id = $1", Ct, claim));
        var again = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { claim } }, Ct);
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);
        var second = again.Json.GetProperty("id").GetGuid();
        Assert.Equal(second, await _h.ScalarAsync<Guid>("select payment_run_id from hrm.expense_claims where id = $1", Ct, claim));

        // FR-XM-32: the run that pays a claim is made by nobody whose own claim it is, and its approval request names the person paid as a subject.
        var own = await _h.UserAsync(Ct, null, "payroll_manager");
        var mine = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        await _h.LinkAsync(mine, own, elsewhere, Ct);
        var mineClaim = await ApprovedClaimAsync(p, mine, category, 50m);
        var refused = await _h.PostAsync(own, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { mineClaim } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.pay.run.own_pay", refused.Body, StringComparison.Ordinal);
        var theirs = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { mineClaim } }, Ct);
        Assert.True(theirs.Status == HttpStatusCode.Created, theirs.Body);
        var third = theirs.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(third);
        await p.Rig.RunJobsAsync();
        Assert.True((await _h.PostAsync(p.Rig.Manager, $"{Runs}/{third}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{third}/review", new { }, Ct)).Status);
        var subjects = await _h.ScalarAsync<string>("select (select e->>'subjects' from jsonb_array_elements(stage_log) e where e->>'stage' = 'in_review' limit 1) from hrm.pay_runs where id = $1", Ct, third);
        Assert.Contains(own.ToString(), subjects, StringComparison.Ordinal);

        // Without the right to pay claims the run is not made at all.
        var clerk = await _h.UserAsync(Ct);
        await _h.AssignAsync(clerk, await _h.RoleAsync(Ct, ["hrm.pay.run", "hrm.pay_runs.read"], [("*", "all")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(clerk, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(clerk, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct)).Status);
    }

    // ------------------------------------------------------------------ held_release (Build item 10)

    [Fact]
    public async Task FR_HRM_PAY_09_FR_XM_05_S162b_a_salary_released_for_a_separate_run_is_paid_once_exactly_as_calculated_by_a_held_release_run()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var paid = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var held = await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");

        // The month's run; the second employee is held, the run is locked with them.
        var first = await p.Rig.RunAsync();
        await p.Rig.AskAsync(first);
        await p.Rig.RunJobsAsync();
        var hold = await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = held, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        var holdId = hold.Json.GetProperty("id").GetGuid();
        await LockAsync(p, first);
        var heldResult = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, held);
        var before = await p.Rig.HashesAsync(first);

        // "Pay now" is offered only where the company chose it.
        var off = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{holdId}/release", new { reason = "Cleared", payWith = "separate_run" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, off.Status);
        Assert.Contains("errors.hrm.pay.run.separate_run_off", off.Body, StringComparison.Ordinal);
        await p.Rig.SettingAsync("hrm.pay.hold_release_mode", "separate_run");
        var asked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{holdId}/release", new { reason = "Cleared", payWith = "separate_run" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Agreed" }, Ct)).Status);
        Assert.Equal("released|separate_run", await _h.ScalarAsync<string>("select status || '|' || release_mode from hrm.salary_holds where id = $1", Ct, holdId));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 and payload->>'paid_with' = 'separate_run'", Ct, OffCycleEvents.HoldReleased, holdId));

        // The held run's own payment leaves the released salary to its release run (the next regular run would too).
        Assert.True((await p.BatchesAsync(first)).Status == HttpStatusCode.OK);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where result_id = $1", Ct, heldResult));

        // The release run needs a component that counts in no base; a taxable one is refused.
        var listed = await _h.GetAsync(holder, $"/api/hrm/held-releases/waiting?payGroupId={p.Rig.Group}", Ct);
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body);
        Assert.Equal(40_000m, listed.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("holdId").GetGuid() == holdId).GetProperty("net").GetDecimal());
        var taxable = await p.Rig.ComponentAsync("reimbursement", 90, PayRunRig.Version(p.Rig.Period.Start.AddDays(-400), "manual"), oneTime: true);
        var refused = await _h.PostAsync(asker, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.HeldRelease, holdIds = new[] { holdId }, releaseComponentId = taxable.Id }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.pay.run.release_component", refused.Body, StringComparison.Ordinal);
        var passThrough = await ReimbursementComponentAsync(p);
        var created = await _h.PostAsync(asker, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.HeldRelease, holdIds = new[] { holdId }, releaseComponentId = passThrough.Id }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var release = created.Json.GetProperty("id").GetGuid();
        Assert.Equal(release, await _h.ScalarAsync<Guid>("select release_run_id from hrm.salary_holds where id = $1", Ct, holdId));

        // Paid once: the database refuses a line for the original held result and its reversal; the hold is never moved to another run.
        var batch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 limit 1", Ct, first);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_payment_line_paid_once", """
                insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'generated', $4, $5, 40000, 'pending', now(), $6, now(), $6, 1)
                """, Guid.CreateVersion7(), p.Rig.Company, batch, heldResult, first, holder);
            await RefusedAsync(login, "ck_pay_result_reversal_released", """
                insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by) values ($1, $2, $3, 'by hand', $4, now(), now(), $4)
                """, Guid.CreateVersion7(), p.Rig.Company, heldResult, releaser);
            await RefusedAsync(login, "ck_salary_holds_rules", "update hrm.salary_holds set release_run_id = $2 where id = $1", holdId, first);
        }

        var reverse = await _h.PostAsync(asker, $"/api/hrm/pay-results/{heldResult}/reverse", new { reason = "no" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reverse.Status);
        Assert.Contains("errors.hrm.pay.reversal.paid", reverse.Body, StringComparison.Ordinal);
        var second = await _h.PostAsync(asker, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.HeldRelease, holdIds = new[] { holdId }, releaseComponentId = passThrough.Id }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Contains("errors.hrm.pay.run.hold_not_waiting", second.Body, StringComparison.Ordinal);

        // Calculated: one pass-through line of exactly the held net, naming the held period; no statutory line, no recalculation.
        await p.Rig.AskAsync(release);
        await p.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(release)).GetProperty("status").GetString());
        Assert.Equal(40_000m, await p.NetAsync(release, held));
        Assert.Equal($"{passThrough.Id}|40000.0000|{PayRunRig.Iso(p.Rig.Period.Start)}", await _h.ScalarAsync<string>("""
            select string_agg(l.component_id || '|' || l.amount || '|' || l.period_start, ',') from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1
            """, Ct, release));

        // Locked: the hold is paid by its run (released_paid); its batch pays the release run's result; the held run never changed (FR-XM-05).
        await LockAsync(p, release);
        Assert.Equal($"released_paid|{release}", await _h.ScalarAsync<string>("select status || '|' || release_run_id from hrm.salary_holds where id = $1", Ct, holdId));
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_salary_holds_rules", "update hrm.salary_holds set release_run_id = null, status = 'released' where id = $1", holdId);
        }

        // Reopened before payment (a second person approves): the hold is released again, still reserved for its run; locked again, it is paid by it again.
        var reopen = await _h.PostAsync(asker, $"{Runs}/{release}/reopen", new { reason = "Check the release again" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{reopen.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "ok" }, Ct)).Status);
        Assert.Equal($"released|{release}", await _h.ScalarAsync<string>("select status || '|' || release_run_id from hrm.salary_holds where id = $1", Ct, holdId));
        await LockAsync(p, release);
        Assert.Equal("released_paid", await _h.ScalarAsync<string>("select status from hrm.salary_holds where id = $1", Ct, holdId));

        Assert.Equal(PayRunKinds.HeldRelease, await _h.ScalarAsync<string>("select payload->>'kind' from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 order by occurred_at desc limit 1", Ct, PayRunEvents.Finalized, release));
        Assert.True((await p.BatchesAsync(release)).Status == HttpStatusCode.OK);
        Assert.Equal(40_000m, await _h.ScalarAsync<decimal>("""
            select sum(l.amount) from hrm.payment_lines l join hrm.payment_batches b on b.id = l.batch_id join hrm.pay_results r on r.id = l.result_id
            where b.pay_run_id = $1 and r.pay_run_id = $1 and r.employment_id = $2
            """, Ct, release, held));
        Assert.Equal(before, await p.Rig.HashesAsync(first));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where result_id = $1", Ct, heldResult));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, release, paid)); // members: the held only
    }

    // ------------------------------------------------------------------ review S1.62 (docs/reviews/S1.62-review.md)

    [Fact]
    public async Task FR_HRM_PAY_09_FR_XM_05_S162b_review_a_release_run_pays_only_earlier_held_periods_and_keeps_the_held_run_final_and_takes_no_hold()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var held = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");
        await p.Rig.SettingAsync("hrm.pay.hold_release_mode", "separate_run");

        // The salary is held in the month's run (locked), then released for a separate run; the month before is still open.
        var earlierPeriod = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, p.Rig.Group, p.Rig.Period.Start.AddMonths(-1));
        var first = await p.Rig.RunAsync();
        await p.Rig.AskAsync(first);
        await p.Rig.RunJobsAsync();
        var hold = await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = held, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        var holdId = hold.Json.GetProperty("id").GetGuid();
        await LockAsync(p, first);
        var listedHold = (await _h.GetAsync(holder, $"/api/hrm/salary-hold-views?payGroupId={p.Rig.Group}", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == holdId);
        Assert.True(listedHold.GetProperty("separateRunOffered").GetBoolean()); // finding 7: the dialog offers "pay now" from the company's setting
        var asked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{holdId}/release", new { reason = "Cleared", payWith = "separate_run" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);

        // Finding 5: a release run of the earlier open period neither lists nor pays it; one of the held period does.
        var passThrough = await ReimbursementComponentAsync(p);
        var earlier = await _h.GetAsync(holder, $"/api/hrm/held-releases/waiting?payGroupId={p.Rig.Group}&payPeriodId={earlierPeriod}", Ct);
        Assert.True(earlier.Status == HttpStatusCode.OK, earlier.Body);
        Assert.Empty(earlier.Json.GetProperty("items").EnumerateArray());
        var tooEarly = await _h.PostAsync(asker, Runs, new { payGroupId = p.Rig.Group, payPeriodId = earlierPeriod, kind = PayRunKinds.HeldRelease, holdIds = new[] { holdId }, releaseComponentId = passThrough.Id }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, tooEarly.Status);
        Assert.Contains("errors.hrm.pay.run.hold_not_waiting", tooEarly.Body, StringComparison.Ordinal);
        var created = await _h.PostAsync(asker, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.HeldRelease, releaseComponentId = passThrough.Id }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var release = created.Json.GetProperty("id").GetGuid();

        // Finding 1: while a release run holds the salary, the held run never leaves its final status: the reopen is refused, and so is the database update.
        var reopen = await _h.PostAsync(asker, $"{Runs}/{first}/reopen", new { reason = "Change the held run" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reopen.Status);
        Assert.Contains("errors.hrm.pay.run.reopen_released", reopen.Body, StringComparison.Ordinal);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_pay_run_released_hold", ReopenSql, first); // a reopen the lock rule would let through
        }

        // Finding 2: nobody is held in a run that only pays what was decided elsewhere.
        await p.Rig.AskAsync(release);
        await p.Rig.RunJobsAsync();
        var holdAgain = await _h.PostAsync(holder, $"{Runs}/{release}/holds", new { employmentId = held, reason = "Hold the release" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, holdAgain.Status);
        Assert.Contains("errors.hrm.pay.hold.run_not_holdable", holdAgain.Body, StringComparison.Ordinal);

        // Cancelled before its review, the release run lets the salary go: the held run may be reopened again (only the database rule is asked here).
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(asker, $"{Runs}/{release}/cancel", new { reason = "made by mistake" }, Ct)).Status);
        Assert.True(await _h.ScalarAsync<bool>("select release_run_id is null from hrm.salary_holds where id = $1", Ct, holdId));
        await using (var c = await fx.OpenTenantAsync(_h.Code, TenantLogins.Owner, Ct))
        await using (var tx = await c.BeginTransactionAsync(Ct))
        {
            await AccessHarness.ExecAsync(c, ReopenSql, Ct, first);
            await tx.RollbackAsync(Ct);
        }
    }

    [Fact]
    public async Task FR_HRM_EXP_06_S162b_review_an_expense_payment_run_pays_only_claims_in_the_makers_scope_takes_no_hold_and_an_exclusion_lets_the_claims_go()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var other = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var category = await CategoryAsync(p, await ReimbursementComponentAsync(p));
        var claim = await ApprovedClaimAsync(p, employee, category, 120m);
        var otherClaim = await ApprovedClaimAsync(p, other, category, 80m);

        // Finding 4: a maker whose scope on claims is their own sees no claim waiting and makes no run of other people's claims.
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ["hrm.pay.run", "hrm.pay_runs.read", "hrm.pay.expense_payment.create", "hrm.expense_claims.read", "hrm.pay_groups.read", "hrm.pay_periods.read"],
            [("hrm.pay_runs", "all"), ("hrm.pay_groups", "all"), ("hrm.pay_periods", "all"), ("hrm.expense_claims", "own")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        var seen = await _h.GetAsync(narrow, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct);
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        Assert.Empty(seen.Json.GetProperty("items").EnumerateArray());
        var named = await _h.PostAsync(narrow, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { claim } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, named.Status);
        Assert.Contains("errors.hrm.pay.run.claim_not_waiting", named.Body, StringComparison.Ordinal);
        var all = await _h.PostAsync(narrow, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, all.Status);
        Assert.Contains("errors.hrm.pay.run.no_members", all.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.expense_claims where id = any($1) and payment_run_id is not null", Ct, new[] { claim, otherClaim }));

        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        var created = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();

        // Finding 2: a person paid claims is never held in the run, so no claim is answered "reimbursed" without a payment.
        var hold = await _h.PostAsync(payer, $"{Runs}/{run}/holds", new { employmentId = employee, reason = "Clearance first" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, hold.Status);
        Assert.Contains("errors.hrm.pay.hold.run_not_holdable", hold.Body, StringComparison.Ordinal);

        // R-738: excluding a person before the review lets their claims go (input cancelled, reservation cleared); the other stays reserved.
        var excluded = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { employee }, reason = "Pay with the next run" }, Ct);
        Assert.True(excluded.Status == HttpStatusCode.OK, excluded.Body);
        Assert.True(await _h.ScalarAsync<bool>("select payment_run_id is null from hrm.expense_claims where id = $1", Ct, claim));
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select string_agg(distinct status, ',') from hrm.pay_inputs where source_id = $1", Ct, claim));
        Assert.Equal(run, await _h.ScalarAsync<Guid>("select payment_run_id from hrm.expense_claims where id = $1", Ct, otherClaim));
        var waiting = await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct);
        Assert.Equal([claim], waiting.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("claimId").GetGuid()).ToArray());
    }

    [Fact]
    public async Task FR_HRM_PAY_09_FR_XM_27_S162b_review_the_next_regular_run_never_pays_a_salary_its_own_run_or_a_release_run_pays()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var early = await p.EmployeeAsync(50_000m, p.Offline("cash")); // held, released before the lock: paid by its own run
        var separate = await p.EmployeeAsync(40_000m, p.Offline("cash")); // held, released after the lock for a separate run
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");
        await p.Rig.SettingAsync("hrm.pay.hold_release_mode", "separate_run");

        var earlierPeriod = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, p.Rig.Group, p.Rig.Period.Start.AddMonths(-1));
        var first = await p.Rig.RunAsync(earlierPeriod);
        await p.Rig.AskAsync(first);
        await p.Rig.RunJobsAsync();
        async Task<Guid> HoldAsync(Guid employment)
        {
            var made = await _h.PostAsync(holder, $"{Runs}/{first}/holds", new { employmentId = employment, reason = "Clearance first" }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        async Task ReleaseAsync(Guid hold, string? payWith)
        {
            var asked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{hold}/release", payWith is null ? new { reason = "Cleared" } : new { reason = "Cleared", payWith }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
        }

        var earlyHold = await HoldAsync(early);
        var separateHold = await HoldAsync(separate);
        await ReleaseAsync(earlyHold, null);
        await LockAsync(p, first);
        await ReleaseAsync(separateHold, "separate_run");
        Assert.True((await p.BatchesAsync(first)).Status == HttpStatusCode.OK);
        var earlyResult = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, early);
        var separateResult = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, separate);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where result_id = $1", Ct, earlyResult));

        // The next period's regular run: its batches pay its own results only (finding 9 and the separate_run release, review item 10).
        var next = await p.Rig.RunAsync();
        await p.Rig.AskAsync(next);
        await p.Rig.RunJobsAsync();
        await LockAsync(p, next);
        var batches = await p.BatchesAsync(next);
        Assert.True(batches.Status == HttpStatusCode.OK, batches.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where result_id = $1", Ct, earlyResult));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where result_id = $1", Ct, separateResult));
    }

    /// <summary>Validates, has a payroll approver who prepared nothing approve, makes the company live (once) and locks a calculated run.</summary>
    private async Task LockAsync(PaymentRig p, Guid run)
    {
        var status = (await p.Rig.SummaryAsync(run)).GetProperty("status").GetString();
        if (status != "validated") // a test may have validated it itself to read the answer
        {
            Assert.Equal("calculated", status);
            var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
            Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        }

        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var review = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        await _h.PostAsync(p.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = p.Rig.Company, overrideReason = "test company, not fully set up" }, Ct); // live already after the first lock
        var locked = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>A reimbursement component open to one-time amounts whose version sets no flag (it counts in no base).</summary>
    private static Task<(Guid Id, string Code)> ReimbursementComponentAsync(PaymentRig p) =>
        p.Rig.ComponentAsync("reimbursement", 80, new { validFrom = PayRunRig.Iso(p.Rig.Period.Start.AddDays(-400)), method = "manual", proRataRule = "none", statutoryFlags = new { } }, oneTime: true);

    private async Task<Guid> CategoryAsync(PaymentRig p, (Guid Id, string Code) component)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.expense_categories (id, company_id, code, name_i18n, reimbursement_component_id, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"Travel"}', $4, now(), $5, now(), $5, 1)
            """, Ct, id, p.Rig.Company, PayRunRig.Code("CAT"), component.Id, BaselineSeed.SystemUserId);
        return id;
    }

    /// <summary>An approved claim of one line (what S1.42's approval leaves): routed payment_batch with payment status pending unless told otherwise.</summary>
    private async Task<Guid> ApprovedClaimAsync(PaymentRig p, Guid employment, Guid category, decimal amount, string via = "payment_batch")
    {
        var id = Guid.CreateVersion7();
        var currency = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, p.Rig.Group);
        await _h.ExecAsync("""
            insert into hrm.expense_claims (id, company_id, claim_no, employment_id, currency_code, total_amount, reimburse_via, status, approved_total, payment_status, needs_finance, branch_id,
                                            created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, 'approved', $6, 'pending', false, $8, now(), $9, now(), $9, 1)
            """, Ct, id, p.Rig.Company, PayRunRig.Code("EXP"), employment, currency.Trim(), amount, via, p.Rig.Place.Branch, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.expense_claim_lines (id, company_id, claim_id, category_id, expense_date, amount, approved_amount, cost_allocation, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $6, '{}', now(), $7, now(), $7, 1)
            """, Ct, Guid.CreateVersion7(), p.Rig.Company, id, category, p.Rig.Period.Start, amount, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task RefusedAsync(string login, string constraint, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }
}
