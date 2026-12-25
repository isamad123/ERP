using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Loans;

/// <summary>
/// Loans of a person who moves to another company of the group (slice S1.75b; FR-XM-30, FR-HRM-LON-03, LON-07, R-2067, R-2068): the rest moves once, after the first company's last
/// payroll, with its installments as they were; what cannot move is named; each company gets its own accounting event; no permission or scope of one company reaches the other.
/// </summary>
public sealed partial class LoanTests
{
    /// <summary>Two companies whose monthly pay groups pay in one currency.</summary>
    private async Task<(Rig First, Rig Second)> GroupOfCompaniesAsync()
    {
        var (first, second) = (await RigAsync(), await RigAsync());
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, first.Group, second.Group);
        return (first, second);
    }

    private async Task<Guid> TypeOfAsync(Rig rig, string code, string kind = "loan")
    {
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "loan", LoanParameters(new { interestMethod = "flat", annualInterestPercent = 12 }), Today.AddYears(-5), Ct);
        var created = await _h.PostAsync(rig.Hr, Types, new { companyId = rig.Company, code, nameI18n = new { en = "Staff loan", ur = "عملے کا قرض" }, kind, policyId = policy, deductionComponentId = rig.Deduction }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        return created.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> TransferAsync(Rig from, Rig to, Guid employment, DateOnly date, string loans)
    {
        var moved = await _h.PostAsync(from.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = to.Company, effectiveDate = Iso(date),
            assignment = new { orgUnitId = to.Place.OrgUnit, branchId = to.Place.Branch, title = "Officer", payGroupId = to.Group },
            carryOver = new { loans }, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        return moved.Json.GetProperty("id").GetGuid();
    }

    private async Task DispatchAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 6; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    /// <summary>The event the lock of a run publishes, as far as the loan transfer reads it (these tests lock by the rig's shortcut).</summary>
    private Task FinalizedAsync(Rig rig, Guid run) => _h.ExecAsync("""
        insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
        values ($1, now(), 'hrm.pay_run.finalized', 'hrm.pay_run', $2::uuid, jsonb_build_object('pay_run_id', $2::uuid, 'company_id', $3::uuid), jsonb_build_object('actor', $4::uuid))
        """, Ct, Guid.CreateVersion7(), run, rig.Company, rig.Payroll);

    private async Task<Dictionary<string, JsonElement>> StatesAsync(Guid user, Guid employment)
    {
        var view = await _h.GetAsync(user, $"/api/hrm/employments/{employment}/loan-transfer", Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        return view.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("loanNo").GetString()!, i => i.Clone());
    }

    private Task<string> LedgerAsync(Guid loan) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(kind || ':' || trim_scale(amount), ',' order by kind), '') from hrm.loan_transactions where loan_id = $1", Ct, loan);

    private Task<string> InstallmentsAsync(Guid loan, string status) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(trim_scale(principal_amount) || '+' || trim_scale(interest_amount), ',' order by seq), '') from hrm.loan_installments where loan_id = $1 and status = $2", Ct, loan, status);

    [Fact]
    public async Task S175b_FR_XM_30_FR_HRM_LON_03_07_a_carried_loan_moves_once_after_the_last_payroll_with_its_installments_as_they_were()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        var typeThere = await TypeOfAsync(second, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 90_000m, 3); // flat 12% a year over 3 months: 2,700 interest; 30,000 + 900 a month
        await DisburseAsync(first, loan);
        var planned = await InstallmentsAsync(loan, "scheduled");
        Assert.Equal("30000+900,30000+900,30000+900", planned);
        var number = await _h.ScalarAsync<string>("select loan_no from hrm.loans where id = $1", Ct, loan);

        // The move takes effect: the last month's payroll of the first company is still to come, so the loan waits and nothing is written.
        var next = await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await DispatchAsync();
        Assert.Equal("waiting_payroll", (await StatesAsync(first.Payroll, staff.Employment))[number].GetProperty("state").GetString());
        Assert.Equal("active", await StatusAsync(loan));

        // That payroll recovers the installment of the month; then the rest moves, by the event of the lock.
        var run = await RunAsync(first, first.Period);
        await CalculateAsync(first, run, first.Period);
        Assert.Equal(1, (await LockAndPostAsync(run)).Recovered);
        await _h.ExecAsync("update hrm.loan_installments set status = 'held' where loan_id = $1 and seq = 3", Ct, loan); // HR put the last one on hold
        await FinalizedAsync(first, run);
        await DispatchAsync();
        Assert.Equal("transferred", await StatusAsync(loan));
        Assert.Equal("disbursement:90000,recovery:-30000,transfer_out:-60000", await LedgerAsync(loan));
        Assert.Equal("30000+900,30000+900", await InstallmentsAsync(loan, "superseded"));
        var moved = await _h.ScalarAsync<Guid>("select id from hrm.loans where transferred_from_loan_id = $1", Ct, loan);
        Assert.Equal("active", await StatusAsync(moved));
        Assert.Equal("transfer_in:60000", await LedgerAsync(moved));
        Assert.Equal(("30000+900", "30000+900"), (await InstallmentsAsync(moved, "scheduled"), await InstallmentsAsync(moved, "held"))); // as they were: nothing is worked out again, and the hold stays
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from hrm.loans n join hrm.loans o on o.id = n.transferred_from_loan_id
            where n.id = $1 and n.company_id = $2 and n.employment_id = $3 and n.loan_type_id = $4 and n.principal = 60000 and n.interest_rate = o.interest_rate and n.interest_method = o.interest_method
              and n.currency_code = o.currency_code and n.installments = 2 and n.loan_no <> ''
            """, Ct, moved, second.Company, next, typeThere));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.loan_installments i join hrm.pay_periods p on p.id = i.pay_period_id where i.loan_id = $1 and i.seq = 1 and p.pay_group_id = $2 and p.start_date = $3", Ct, moved, second.Group, second.Next.Start));

        // One accounting event per company, the same amount on both sides; the same events again move nothing.
        await FinalizedAsync(first, run);
        await DispatchAsync();
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.loans where employment_id = $1", Ct, next));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from itg.accounting_events where company_id = $1 and source_type = 'hrm.loan.transfer' and lines::text like '%transfer_out%'", Ct, first.Company));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from itg.accounting_events where company_id = $1 and source_type = 'hrm.loan.transfer' and lines::text like '%transfer_in%'", Ct, second.Company));

        // Both companies' ledgers reconcile, and the second company's payroll recovers the next installment.
        foreach (var rig in new[] { first, second })
        {
            var report = await _h.GetAsync(rig.Payroll, $"/api/hrm/loan-reports/reconciliation?companyId={rig.Company}", Ct);
            Assert.True(report.Json.GetProperty("companies").EnumerateArray().All(c => c.GetProperty("reconciles").GetBoolean() && c.GetProperty("outstanding").GetDecimal() == c.GetProperty("expectedOutstanding").GetDecimal()), report.Body);
        }

        var state = (await StatesAsync(first.Payroll, next))[number];
        Assert.Equal(("moved", moved), (state.GetProperty("state").GetString(), state.GetProperty("movedToLoanId").GetGuid()));

        // The database: an ended loan takes no entry, a transfer never brings in another amount or twice.
        async Task Refused(string sql, params object?[] values) =>
            Assert.Equal("ck_loan_transactions_balance", (await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values))).ConstraintName);
        const string Entry = "insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, created_at, created_by) values (gen_random_uuid(), $1, $2, $3, $4, current_date, now(), $1)";
        await Refused(Entry, first.Company, loan, "adjustment", 5m);
        await Refused(Entry, second.Company, moved, "transfer_in", 60_000m);
    }

    [Fact]
    public async Task S175b_FR_XM_30_FR_XM_32_what_cannot_move_is_named_HR_chooses_a_type_and_settle_leaves_the_loan()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var type = await TypeOfAsync(first, Code("LT"));
        var typeThere = await TypeOfAsync(second, Code("LT")); // another code: HR has to say it is the same thing
        var advanceThere = await TypeOfAsync(second, Code("AD"), "advance");
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var settled = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 90_000m, 3);
        var left = await ApplyAndApproveAsync(first, settled, type, 60_000m, 2);
        await DisburseAsync(first, loan);
        await DisburseAsync(first, left, "BANK-REF-2");
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await TransferAsync(first, second, settled.Employment, first.Next.Start, "settle");
        var run = await RunAsync(first, first.Period);
        await CalculateAsync(first, run, first.Period);
        await LockAndPostAsync(run);
        await FinalizedAsync(first, run);
        await DispatchAsync();

        var number = await _h.ScalarAsync<string>("select loan_no from hrm.loans where id = $1", Ct, loan);
        Assert.Equal("needs_type", (await StatesAsync(first.Payroll, staff.Employment))[number].GetProperty("state").GetString());
        var leftNo = await _h.ScalarAsync<string>("select loan_no from hrm.loans where id = $1", Ct, left);
        Assert.Equal("left", (await StatesAsync(first.Payroll, settled.Employment))[leftNo].GetProperty("state").GetString());
        Assert.Equal("active", await StatusAsync(left));

        // The push needs its permission, both companies in scope, and is never for one's own loans; a type of another kind is refused.
        var path = $"/api/hrm/employments/{staff.Employment}/loan-transfer";
        object Map(Guid to) => new { maps = new[] { new { loanId = loan, toLoanTypeId = to } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(first.Payroll, path, Map(typeThere), Ct)).Status);
        async Task<Guid> MoverAsync(Guid? company)
        {
            var user = await _h.UserAsync(Ct);
            await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.loans.read", "hrm.loans.transfer"], [("*", "all")]), company, Today.AddDays(-1), null, Ct);
            return user;
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(await MoverAsync(first.Company), path, Map(typeThere), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(await MoverAsync(second.Company), path, Ct)).Status);
        var mover = await MoverAsync(null);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(mover, path, Map(advanceThere), Ct)).Status);
        Assert.Equal(JsonValueKind.Null, (await StatesAsync(mover, staff.Employment))[number].GetProperty("balance").ValueKind); // GHR-06: no amount without the salary class
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, staff.Employment, mover);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(mover, path, Map(typeThere), Ct)).Status);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, staff.Employment, staff.User);

        var done = await _h.PostAsync(mover, path, Map(typeThere), Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(1, done.Json.GetProperty("moved").GetInt32());
        Assert.Equal("transferred", await StatusAsync(loan));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(mover, path, Map(typeThere), Ct)).Status); // it moved already
        var nothing = await _h.PostAsync(mover, $"/api/hrm/employments/{settled.Employment}/loan-transfer", new { }, Ct);
        Assert.Equal(0, nothing.Json.GetProperty("moved").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.GetAsync(mover, $"/api/hrm/employments/{settled.Manager}/loan-transfer", Ct)).Status); // no transfer
    }
}
