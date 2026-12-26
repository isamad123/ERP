using System.Net;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// A loan that moves with its borrower while a payroll run holds its installment (slice S1.75b, review H1; FR-HRM-LON-03, FR-XM-05, FR-XM-30, R-2180, R-2186), through the real calculation,
/// approval, transfer, event dispatcher and lock: what the salary loses is always what a loan gets, once.
/// </summary>
public sealed partial class PayRunLockTests
{
    /// <summary>A second company whose group pays in the same currency and has a loan type of the same code; the loan has a second installment in the month after the run's.</summary>
    private async Task<(PayRunRig Other, Guid Next)> SecondCompanyAsync(Stage s, Guid loan, decimal installment)
    {
        var other = await PayRunRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, s.Rig.Group, other.Group);
        var component = await other.ComponentAsync("deduction", 4, PayRunRig.Version(other.Period.Start.AddDays(-400), "manual"), oneTime: true);
        await _h.ExecAsync("""
            insert into hrm.loan_types (id, company_id, code, name_i18n, kind, deduction_component_id, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, t.code, t.name_i18n, t.kind, $3, true, false, now(), $4, now(), $4, 1 from hrm.loan_types t join hrm.loans l on l.loan_type_id = t.id where l.id = $5
            """, Ct, Guid.CreateVersion7(), other.Company, component.Id, BaselineSeed.SystemUserId, loan);
        var next = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, s.Rig.Group, s.Rig.Period.End.AddDays(1));
        await _h.ExecAsync("""
            insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 2, $4, $5, 0, 'scheduled', now(), $6, now(), $6, 1)
            """, Ct, Guid.CreateVersion7(), s.Rig.Company, loan, next, installment, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, created_at, created_by)
            values ($1, $2, $3, 'adjustment', $4, $5, 'test', now(), $6)
            """, Ct, Guid.CreateVersion7(), s.Rig.Company, loan, installment, s.Rig.Period.Start.AddDays(-20), BaselineSeed.SystemUserId);
        // The month before the run's has no payroll left: a move from the first day of the run's month waits for nothing there.
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where pay_group_id = $1 and end_date = $2", Ct, s.Rig.Group, s.Rig.Period.Start.AddDays(-1));
        return (other, next);
    }

    /// <summary>HR records the move from the first day of the run's month, and its events are delivered.</summary>
    private async Task<Guid> MoveAsync(Stage s, PayRunRig other, Guid employment)
    {
        var moved = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = other.Company, effectiveDate = PayRunRig.Iso(s.Rig.Period.Start), carryOver = new { loans = "carry" }, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
            assignment = new { orgUnitId = other.Place.OrgUnit, branchId = other.Place.Branch, title = "Officer", payGroupId = other.Group },
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        await DeliverAsync(s);
        return moved.Json.GetProperty("id").GetGuid();
    }

    private async Task DeliverAsync(Stage s)
    {
        await using var jobs = await s.Rig.JobsAsync();
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 6; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    private Task<string> LedgerAsync(Guid loan) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(kind || ':' || trim_scale(amount), ',' order by kind), '') from hrm.loan_transactions where loan_id = $1", Ct, loan);

    private Task<decimal> DeductedAsync(Guid run, Stage s) =>
        _h.ScalarAsync<decimal>("select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2", Ct, run, s.LoanDeduction.Id);

    [Fact]
    public async Task S175b_review_H1_FR_XM_30_FR_HRM_LON_03_a_loan_waits_for_a_run_that_holds_its_installment_and_moves_after_the_real_lock_one_installment_a_month()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var borrower = await EmployeeAsync(s, 90_000m);
        var (loan, installment) = await LoanAsync(s, borrower, 7_500m);
        var (other, _) = await SecondCompanyAsync(s, loan, 7_500m);
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);

        // The move is recorded after the approval, dated before the run's month: nothing of the last month is left, but this run has deducted an installment.
        var next = await MoveAsync(s, other, borrower);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.loans where id = $1", Ct, loan));
        Assert.Equal("waiting_payroll", await _h.ScalarAsync<string>("select transfer_waiting from hrm.loans where id = $1", Ct, loan));

        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal(1, locked.Json.GetProperty("loans").GetProperty("recovered").GetInt32());
        Assert.Equal(7_500m, await DeductedAsync(run, s));
        Assert.Equal("deducted", await _h.ScalarAsync<string>("select status from hrm.loan_installments where id = $1", Ct, installment));

        // The lock's event moves the rest: what the salary lost is off the loan, and the new company has only what is left.
        await DeliverAsync(s);
        Assert.Equal("adjustment:7500,disbursement:7500,recovery:-7500,transfer_out:-7500", await LedgerAsync(loan));
        var moved = await _h.ScalarAsync<Guid>("select id from hrm.loans where employment_id = $1", Ct, next);
        Assert.Equal("transfer_in:7500", await LedgerAsync(moved));
        Assert.True(await _h.ScalarAsync<bool>("select transfer_waiting is null and status = 'transferred' from hrm.loans where id = $1", Ct, loan));

        // R-2186: the first company recovered this month's installment, so the new company's first one is next month's, though its period of this month is still free.
        Assert.Equal(s.Rig.Period.End.AddDays(1), await _h.ScalarAsync<DateOnly>("select min(p.start_date) from hrm.loan_installments i join hrm.pay_periods p on p.id = i.pay_period_id where i.loan_id = $1", Ct, moved));
    }

    [Fact]
    public async Task S175b_review_H1_FR_XM_05_FR_HRM_LON_03_a_loan_that_changes_between_the_read_and_the_save_of_a_calculation_is_never_deducted_without_being_reduced()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var stays = await EmployeeAsync(s, 50_000m);
        var mover = await EmployeeAsync(s, 90_000m);
        var held = await EmployeeAsync(s, 80_000m);
        var (loan, _) = await LoanAsync(s, mover, 7_500m);
        var (other, _) = await SecondCompanyAsync(s, loan, 7_500m);
        var (kept, installment) = await LoanAsync(s, held, 4_000m);
        var desk = await _h.UserAsync(Ct);
        await _h.AssignAsync(desk, await _h.RoleAsync(Ct, ["hrm.loans.read", "hrm.loans.installments_adjust"], [("*", "all")]), null, s.Rig.Today.AddDays(-1), null, Ct);
        var run = await s.Rig.RunAsync();
        await s.Rig.AskAsync(run);

        // The calculation has read the loans of its employees and stands still; one borrower moves and another's installment is put on hold; then it goes on and saves.
        var gate = new PauseGate(pauseOnCall: 1);
        await using (var jobs = await s.Rig.JobsAsync())
        {
            var working = jobs.RunUntilIdleAsync(jobs.Worker(extra: gate.Register), Ct);
            await gate.Reached.Task.WaitAsync(Ct);
            await MoveAsync(s, other, mover);
            Assert.Equal("transferred", await _h.ScalarAsync<string>("select status from hrm.loans where id = $1", Ct, loan)); // no result line named it yet
            var hold = await _h.PostAsync(desk, $"/api/hrm/loans/{kept}/installments/{installment}/adjust", new { action = "hold", reason = "Agreed with the employee" }, Ct);
            Assert.True(hold.Status == HttpStatusCode.OK, hold.Body);
            gate.Release.SetResult();
            await working;
        }

        // The one who moved is out of the run when it finishes. The held installment is in the pay of the other, and no installment names the line: the salary would lose it for nothing.
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, mover));
        Assert.Equal(4_000m, await DeductedAsync(run, s));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.loan_installments where loan_id = any($1) and pay_result_line_id is not null", Ct, (object)new[] { loan, kept }));
        await ApprovedAsync(s, run);
        var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal(("errors.hrm.pay.run.loan_changed", 1), (refused.Json.GetProperty("title").GetString(), refused.Json.GetProperty("loansChanged").GetInt32()));
        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));

        // Calculated again with fresh data nothing is deducted, and the lock goes through; both loans still owe all of it.
        await s.Rig.AskAsync(run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true });
        await s.Rig.RunJobsAsync();
        Assert.Equal(0m, await DeductedAsync(run, s));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = any($2)", Ct, run, new[] { stays, held }));
        await ApprovedAsync(s, run);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal("disbursement:4000", await LedgerAsync(kept));
        Assert.Equal("transfer_in:15000", await LedgerAsync(await _h.ScalarAsync<Guid>("select id from hrm.loans where transferred_from_loan_id = $1", Ct, loan)));
    }
}
