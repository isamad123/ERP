using System.Net;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Payments;
using Erp.Kernel.Infrastructure.ControlPlane;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Part G29 (lines A32 and A33; R-3931; FR-HRM-EXP-05, EXP-06, FR-HRM-CMP-05, FR-XM-27): a claim whose salary does not come goes to the next month when the run is locked, for expense and benefit claims alike;
/// nothing is paid twice and nothing is lost, however the run ends. TEST ONLY amounts.
/// </summary>
public sealed partial class PaymentRunTests
{
    /// <summary>What waits in payroll for an expense claim: period, amount and status of each input, the cancelled ones first.</summary>
    private Task<string> ExpenseInputsAsync(Guid claim) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(pay_period_id || '|' || amount::numeric(19,2) || '|' || status, ',' order by status), '') from hrm.pay_inputs where source_type = 'expense_claim' and source_id = $1", Ct, claim);

    private Task<Guid> NextPeriodAsync(PaymentRig p) => _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, p.Rig.Group, p.Rig.Period.End.AddDays(1));

    private static async Task RecalculateAsync(PaymentRig p, Guid run)
    {
        await p.Rig.AskAsync(run, "recalculate", new { reason = "again", freshSnapshot = true });
        await p.Rig.RunJobsAsync();
    }

    private async Task FlagAsync(PaymentRig p, Guid run, string action, params Guid[] people)
    {
        var done = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action, employmentIds = people, reason = "TEST" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
    }

    /// <summary>One live input per claim at any time, and the claim names it.</summary>
    private async Task OneLiveAsync(params Guid[] claims)
    {
        foreach (var claim in claims)
        {
            Assert.Equal(1L, await _h.ScalarAsync<long>("""
                select count(*) from hrm.pay_inputs i where i.source_id = $1 and i.status <> 'cancelled'
                  and i.id = coalesce((select pay_input_id from hrm.expense_claims where id = $1), (select pay_input_id from hrm.benefit_claims where id = $1))
                  and i.pay_period_id = coalesce((select pay_period_id from hrm.expense_claims where id = $1), (select pay_period_id from hrm.benefit_claims where id = $1), i.pay_period_id)
                """, Ct, claim));
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where source_id = $1 and status <> 'cancelled'", Ct, claim));
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-05")]
    [Trait("Requirement", "FR-XM-27")]
    public async Task G29_A33_FR_HRM_EXP_05_FR_XM_27_claims_of_somebody_left_out_go_to_the_next_month_at_the_lock_and_a_reopened_run_neither_loses_nor_doubles_them()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var person = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var benefit = await BenefitClaimAsync(p, await BenefitPlanAsync(p, "payroll"), person, 700m);
        var expense = await ExpenseWithSalaryAsync(p, person, await ReimbursementComponentAsync(p), 300m);
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
            var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            await FlagAsync(p, run, "exclude", person);
            await RecalculateAsync(p, run);
            Assert.Equal($"{p.Rig.Period.Id}|300.00|pending", await ExpenseInputsAsync(expense)); // leaving out alone moves nothing: the person may still be taken in again
            await LockAsync(p, run);
            var next = await NextPeriodAsync(p);
            Assert.Equal($"{p.Rig.Period.Id}|300.00|cancelled,{next}|300.00|pending", await ExpenseInputsAsync(expense));
            Assert.Equal($"{p.Rig.Period.Id}|700.00|cancelled,{next}|700.00|pending", await InputsAsync(benefit));
            Assert.Equal(("approved|pending", "approved|payroll|pending"), (await ExpenseStateAsync(expense), await StateAsync(benefit)));
            await OneLiveAsync(expense, benefit);
            Assert.Contains("claims_moved", await _h.ScalarAsync<string>("select stage_log::text from hrm.pay_runs where id = $1", Ct, run), StringComparison.Ordinal);
            Assert.Equal(0, (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{run}/flags", Ct)).Json.GetProperty("claimsLeftOut").GetProperty("total").GetInt32());

            // The run is reopened and the person taken in: the month's salary comes without the claims, which stay with the month they went to.
            var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
            var reopen = await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "The salary was forgotten" }, Ct);
            Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{reopen.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
            await FlagAsync(p, run, "include", person);
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            Assert.Equal(50_000m, await p.NetAsync(run, person));
            await LockAsync(p, run);
            await OneLiveAsync(expense, benefit);
            await PayInCashAsync(p, run);
            Assert.Equal(("approved|pending", "approved|payroll|pending"), (await ExpenseStateAsync(expense), await StateAsync(benefit)));
            var closed = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"{Runs}/{run}/close", null, Ct);
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body); // nothing waits in the month any more

            // The next month pays both, once.
            _h.Clock.Advance(NoonOf(await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, next)).AddDays(1) - _h.Clock.UtcNow);
            var second = await p.Rig.RunAsync(next);
            await p.Rig.AskAsync(second);
            await p.Rig.RunJobsAsync();
            Assert.Equal(51_000m, await p.NetAsync(second, person));
            await LockAsync(p, second);
            await PayInCashAsync(p, second);
            Assert.Equal(("reimbursed|paid", "paid|payroll|paid"), (await ExpenseStateAsync(expense), await StateAsync(benefit)));
            Assert.Equal(1_000m, await _h.ScalarAsync<decimal>("select sum(l.amount) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id join hrm.pay_components c on c.id = l.component_id where r.employment_id = $1 and c.kind = 'reimbursement'", Ct, person));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-05")]
    [Trait("Requirement", "FR-XM-29")]
    public async Task G29_A33_FR_XM_29_a_claim_stays_where_a_settlement_takes_it_or_no_later_salary_comes_and_a_run_that_is_cancelled_gives_it_back()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var (leaver, settled, other) = (await p.EmployeeAsync(30_000m, p.Offline("cash")), await p.EmployeeAsync(31_000m, p.Offline("cash")), await p.EmployeeAsync(32_000m, p.Offline("cash")));
        var component = await ReimbursementComponentAsync(p);
        var (ofLeaver, ofSettled, ofOther) = (await ExpenseWithSalaryAsync(p, leaver, component, 11m), await ExpenseWithSalaryAsync(p, settled, component, 22m), await ExpenseWithSalaryAsync(p, other, component, 33m));
        var benefit = await BenefitClaimAsync(p, await BenefitPlanAsync(p, "payroll"), leaver, 44m);
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);

            // A run that took the claims and is cancelled (its attendance is opened again) leaves them waiting for the month as before.
            var first = await p.Rig.RunAsync();
            await p.Rig.AskAsync(first);
            await p.Rig.RunJobsAsync();
            Assert.EndsWith("consumed", await ExpenseInputsAsync(ofOther), StringComparison.Ordinal);
            var (asker, approver) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
            var asked = await _h.PostAsync(asker, $"/api/hrm/attendance/periods/{p.Rig.Period.Id}/reopen-request", new { reason = "A week of attendance is missing" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' and (assignee_user_id = $2 or assignee_user_id is null) order by created_at desc limit 1", Ct,
                asked.Json.GetProperty("instanceId").GetGuid(), approver);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
            Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, first));

            var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            Assert.Equal(32_033m, await p.NetAsync(run, other)); // the second run of the month pays it, once
            await FlagAsync(p, run, "exclude", leaver, settled);

            // One left with the month; the other is paid for it by a run of their own (as a final settlement does).
            await _h.ExecAsync("update hrm.employments set separation_date = $2 where id = $1", Ct, leaver, p.Rig.Period.End);
            await _h.ExecAsync("""
                insert into hrm.pay_runs select (jsonb_populate_record(r, jsonb_build_object('id', $2::uuid, 'run_no', $3::text, 'kind', 'correction', 'status', 'created', 'stage_log', '[]'::jsonb, 'workflow_instance_id', null))).* from hrm.pay_runs r where r.id = $1
                """, Ct, run, Guid.CreateVersion7(), PayRunRig.Code("R"));
            await _h.ExecAsync("""
                insert into hrm.pay_run_employees select (jsonb_populate_record(m, jsonb_build_object('id', gen_random_uuid(), 'pay_run_id', (select id from hrm.pay_runs where pay_period_id = $2 and kind = 'correction'), 'status', 'included', 'run_status', 'created', 'validation_flags', '[]'::jsonb))).*
                from hrm.pay_run_employees m where m.pay_run_id = $1 and m.employment_id = $3
                """, Ct, run, p.Rig.Period.Id, settled);
            await RecalculateAsync(p, run);
            await LockAsync(p, run);
            foreach (var claim in new[] { ofLeaver, ofSettled })
            {
                Assert.EndsWith("|pending", await ExpenseInputsAsync(claim), StringComparison.Ordinal);
                Assert.StartsWith(p.Rig.Period.Id.ToString(), await ExpenseInputsAsync(claim), StringComparison.Ordinal);
            }

            Assert.Equal($"{p.Rig.Period.Id}|44.00|pending", await InputsAsync(benefit));
            Assert.Equal(3, (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{run}/flags", Ct)).Json.GetProperty("claimsLeftOut").GetProperty("total").GetInt32()); // payroll is still told
            await PayInCashAsync(p, run);
            Assert.Equal("reimbursed|paid", await ExpenseStateAsync(ofOther));
            var stuck = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"{Runs}/{run}/close", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, stuck.Status); // and the month does not close over them

            // The way out of the benefit claim stays (R-3539), and what is taken out of the month is not in it twice.
            Assert.Equal(HttpStatusCode.OK, (await MoveAsync(approver, benefit, "payment_run")).Status);
            Assert.Equal("approved|payment_run|pending", await StateAsync(benefit));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-05")]
    [Trait("Requirement", "FR-HRM-PAY-11")]
    public async Task G29_A32_FR_HRM_EXP_05_FR_HRM_PAY_11_an_expense_claim_paid_by_its_own_run_is_no_duplicate_of_another_one_that_comes_with_the_salary()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var person = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var component = await ReimbursementComponentAsync(p);
        var alone = await ApprovedClaimAsync(p, person, await CategoryAsync(p, component), 700m);
        var withSalary = await ExpenseWithSalaryAsync(p, person, component, 900m); // the same pay part on purpose
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
            var made = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { alone } }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var payment = made.Json.GetProperty("id").GetGuid();
            await p.Rig.AskAsync(payment);
            var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            Assert.Equal((700m, 50_900m), (await p.NetAsync(payment, person), await p.NetAsync(run, person)));
            foreach (var one in new[] { run, payment })
            {
                var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{one}/validate", null, Ct);
                Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
            }

            // The very same claim a second time is no input at all, not even with every rule switched off: one claim has one input per pay part.
            await using (var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = TenantLogins.DatabaseName(_h.Code) }.ConnectionString))
            {
                await admin.OpenAsync(Ct);
                await Access.AccessHarness.ExecAsync(admin, "set session_replication_role = replica", Ct);
                var twice = await Assert.ThrowsAsync<PostgresException>(() => Access.AccessHarness.ExecAsync(admin,
                    "update hrm.pay_inputs set source_id = $1 where source_type = 'expense_claim' and source_id = $2 and consumed_by_run_id = $3", Ct, alone, withSalary, run));
                Assert.Equal((PostgresErrorCodes.UniqueViolation, "uq_pay_inputs_source_type_source_id_component_id"), (twice.SqlState, twice.ConstraintName));

                // An amount somebody typed for the same pay part beside a paid claim is still named: nobody can tell that it is another debt.
                await Access.AccessHarness.ExecAsync(admin, "update hrm.pay_inputs set source_type = 'manual', source_id = null where source_type = 'expense_claim' and source_id = $1 and consumed_by_run_id = $2", Ct, withSalary, run);
            }

            Assert.False((await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
            Assert.Contains(PayFlags.Duplicate, (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{run}/flags", Ct)).Body, StringComparison.Ordinal);
            Assert.Equal("approved|pending", await ExpenseStateAsync(withSalary));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }
}
