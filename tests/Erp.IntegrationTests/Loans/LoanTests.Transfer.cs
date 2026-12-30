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
        await dispatcher.DrainAsync(_h.Code, Ct);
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

        // Review L3: nor is one loan carried on by two.
        Assert.Equal("uq_loans_transferred_from_loan_id", (await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("""
            insert into hrm.loans select (jsonb_populate_record(l, jsonb_build_object('id', gen_random_uuid(), 'loan_no', 'COPY', 'status', 'applied'))).* from hrm.loans l where l.id = $1
            """, Ct, moved))).ConstraintName);
    }

    [Fact]
    [Trait("ChangeRequest", "CR-201")]
    public async Task S182a_FR_XM_30_FR_HRM_LON_03_an_early_salary_run_of_the_new_company_recovers_no_loan_so_it_moves_no_installment_to_a_later_month()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 90_000m, 3);
        await DisburseAsync(first, loan);
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await DispatchAsync();
        var run = await RunAsync(first, first.Period);
        await CalculateAsync(first, run, first.Period);
        Assert.Equal(1, (await LockAndPostAsync(run)).Recovered);

        // Colleagues of the new company are paid early in the month the first copied installment falls in; the month's regular run is still to come and recovers it.
        await _h.ExecAsync("""
            insert into hrm.pay_runs select (jsonb_populate_record(r, jsonb_build_object('id', gen_random_uuid(), 'run_no', 'EARLY-' || $4::text, 'company_id', $2::uuid, 'pay_group_id', $3::uuid,
                'pay_period_id', $4::uuid, 'kind', 'early_salary', 'status', 'created'))).* from hrm.pay_runs r where r.id = $1
            """, Ct, run, second.Company, second.Group, second.Next.Id);
        await FinalizedAsync(first, run);
        await DispatchAsync();
        var moved = await _h.ScalarAsync<Guid>("select id from hrm.loans where transferred_from_loan_id = $1", Ct, loan);
        Assert.Equal(second.Next.Start, await _h.ScalarAsync<DateOnly>("select min(p.start_date) from hrm.loan_installments i join hrm.pay_periods p on p.id = i.pay_period_id where i.loan_id = $1", Ct, moved));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task S175b_FR_XM_30_FR_XM_32_what_cannot_move_is_named_HR_chooses_a_type_and_settle_leaves_the_loan(bool elsewhere)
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
        var another = await _h.LinkAsync(staff.Employment, mover, elsewhere, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(mover, path, Map(typeThere), Ct)).Status);
        await _h.UnlinkAsync(another, Ct);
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

    /// <summary>The daily pass; answers what it logged.</summary>
    private async Task<string> DailyAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync("hrm.loan_transfer_daily", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal("succeeded", await jobs.StatusAsync(run, Ct));
        return string.Join('\n', await jobs.LogsAsync(run, Ct));
    }

    private Task<string> WaitingAsync(Guid loan) => _h.ScalarAsync<string>("select coalesce(transfer_waiting, '') from hrm.loans where id = $1", Ct, loan);

    private Task<long> NoticesAsync(Guid employment) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.loan.transfer_waiting' and payload ->> 'employment_id' = $1", Ct, employment.ToString());

    /// <summary>The first company's last payroll of these people is over: calculated, locked and announced.</summary>
    private async Task LastPayrollAsync(Rig rig)
    {
        var run = await RunAsync(rig, rig.Period);
        await CalculateAsync(rig, run, rig.Period);
        await LockAndPostAsync(run);
        await FinalizedAsync(rig, run);
        await DispatchAsync();
    }

    [Fact]
    public async Task S175b_review_M2_FR_XM_30_a_loan_that_stays_is_on_the_list_with_its_reason_told_once_and_moves_by_itself_when_the_reason_ends()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var settled = await StaffAsync(first, Today.AddYears(-1));
        var stays = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 90_000m, 3);
        var left = await ApplyAndApproveAsync(first, settled, type, 60_000m, 2);
        var ordinary = await ApplyAndApproveAsync(first, stays, type, 60_000m, 2);
        await DisburseAsync(first, loan);
        await DisburseAsync(first, left, "BANK-REF-2");
        await DisburseAsync(first, ordinary, "BANK-REF-3");
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await TransferAsync(first, second, settled.Employment, first.Next.Start, "settle");
        await LastPayrollAsync(first);

        // Named and told once each (a type is missing; the balance of the other has to be repaid outside payroll, R-2187); the same day's pass says nothing new.
        Assert.Equal(("needs_type", "left", string.Empty), (await WaitingAsync(loan), await WaitingAsync(left), await WaitingAsync(ordinary)));
        await DailyAsync();
        Assert.Equal((1L, 1L, 0L), (await NoticesAsync(staff.Employment), await NoticesAsync(settled.Employment), await NoticesAsync(stays.Employment)));
        await DispatchAsync();
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.loan.transfer_waiting' and published_at is null", Ct));

        // The list of HR: the outstanding loans, all of them or only those of people who moved.
        async Task<Dictionary<Guid, string?>> ListAsync(bool stayedBehind)
        {
            var answer = await _h.GetAsync(first.Payroll, $"/api/hrm/loan-reports/outstanding?companyId={first.Company}&stayedBehind={stayedBehind}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("loanId").GetGuid(), i => i.GetProperty("transferWaiting").GetString());
        }

        Assert.Equal(new Dictionary<Guid, string?> { [loan] = "needs_type", [left] = "left", [ordinary] = null }, await ListAsync(false));
        Assert.Equal(new Dictionary<Guid, string?> { [loan] = "needs_type", [left] = "left" }, await ListAsync(true));

        // The second company makes the loan type: no event says so, the daily pass moves the loan. The one to be settled stays until it is closed.
        await TypeOfAsync(second, code);
        await DailyAsync();
        Assert.Equal(("transferred", "active"), (await StatusAsync(loan), await StatusAsync(left)));
        Assert.Equal([left], (await ListAsync(true)).Keys);
        Assert.Equal((1L, 1L), (await NoticesAsync(staff.Employment), await NoticesAsync(settled.Employment)));
    }

    [Fact]
    public async Task S175b_review_L5_FR_XM_30_two_people_of_one_payroll_go_to_two_companies_that_never_numbered_a_loan_and_both_loans_move()
    {
        // A company's first series of numbers is made on a connection of its own. Whoever goes first has written by the time the other needs one: the pass makes both series before it writes.
        var (first, second) = await GroupOfCompaniesAsync();
        var third = await RigAsync();
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, first.Group, third.Group);
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        var loans = new List<Guid>();
        foreach (var to in new[] { second, third })
        {
            await TypeOfAsync(to, code);
            var staff = await StaffAsync(first, Today.AddYears(-1));
            loans.Add(await ApplyAndApproveAsync(first, staff, type, 60_000m, 2));
            await DisburseAsync(first, loans[^1], "BANK-REF-" + loans.Count);
            await TransferAsync(first, to, staff.Employment, first.Next.Start, "carry");
        }

        await _h.ExecAsync("delete from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = any($1)", Ct, (object)new[] { second.Company, third.Company });
        await LastPayrollAsync(first);
        Assert.Equal(("transferred", "transferred"), (await StatusAsync(loans[0]), await StatusAsync(loans[1])));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = any($1)", Ct, (object)new[] { second.Company, third.Company }));
        Assert.Equal(2L, await _h.ScalarAsync<long>("""
            select count(*) from cfg.numbering_schemes s join aud.change_log c on c.entity_type = 'cfg.numbering_schemes' and c.entity_id = s.id and c.action = 'create'
            where s.document_type = 'hrm.loan_no' and s.company_id = any($1)
            """, Ct, (object)new[] { second.Company, third.Company })); // and both are in the change log
    }

    [Fact]
    public async Task S175b_review_R1_FR_XM_30_one_event_takes_a_loan_through_a_chain_of_three_companies_that_never_numbered_a_loan()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var third = await RigAsync();
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, first.Group, third.Group);
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        await TypeOfAsync(third, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 90_000m, 3);
        await DisburseAsync(first, loan);
        var b = await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await DispatchAsync();
        var c = await TransferAsync(second, third, b, first.Next.Start.AddDays(10), "carry");
        await DispatchAsync();
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where id = $1", Ct, second.Next.Id); // the second company paid nobody that month
        await _h.ExecAsync("delete from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = any($1)", Ct, (object)new[] { second.Company, third.Company });

        // The first company's last payroll moves the loan twice in one transaction: the second move needs a series of numbers after the first one has written.
        await LastPayrollAsync(first);
        var between = await _h.ScalarAsync<Guid>("select id from hrm.loans where employment_id = $1", Ct, b);
        var last = await _h.ScalarAsync<Guid>("select id from hrm.loans where employment_id = $1", Ct, c);
        Assert.Equal(("transferred", "transferred", "active"), (await StatusAsync(loan), await StatusAsync(between), await StatusAsync(last)));
        Assert.Equal(("transfer_in:60000,transfer_out:-60000", "transfer_in:60000"), (await LedgerAsync(between), await LedgerAsync(last)));
        Assert.Equal(await InstallmentsAsync(loan, "superseded"), await InstallmentsAsync(last, "scheduled"));
        Assert.Equal(0L, await NoticesAsync(staff.Employment) + await NoticesAsync(b));
    }

    [Fact]
    public async Task S175b_review_M2_L5_FR_XM_30_the_daily_pass_follows_a_person_through_two_moves_and_one_failed_move_stops_nobody_else()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var third = await RigAsync();
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, first.Group, third.Group);
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        await TypeOfAsync(third, code);
        var fails = await StaffAsync(first, Today.AddYears(-1));
        var twice = await StaffAsync(first, Today.AddYears(-1));
        var failing = await ApplyAndApproveAsync(first, fails, type, 60_000m, 2);
        var chained = await ApplyAndApproveAsync(first, twice, type, 90_000m, 3);
        await DisburseAsync(first, failing);
        await DisburseAsync(first, chained, "BANK-REF-2");

        // One goes on from the second company to the third before the first company's last payroll; the second company's month is over without a run.
        var b = await TransferAsync(first, second, twice.Employment, first.Next.Start, "carry");
        await DispatchAsync();
        var c = await TransferAsync(second, third, b, first.Next.Start.AddDays(10), "carry");
        await DispatchAsync();
        await TransferAsync(first, second, fails.Employment, first.Next.Start, "carry");
        Assert.Equal(("active", "active"), (await StatusAsync(failing), await StatusAsync(chained)));

        // Nobody can get a loan in the second company under this principal: a fault of one person's move (review L5).
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await Access.AccessHarness.ExecAsync(owner, $"""
                create or replace function hrm.test_refuse_loan() returns trigger language plpgsql as $$ begin raise exception 'test fault' using errcode = '23514'; end $$;
                create trigger zz_test_refuse_loan before insert on hrm.loans for each row when (new.company_id = '{second.Company}' and new.principal = 30000) execute function hrm.test_refuse_loan();
                """, Ct);
        }

        try
        {
            await LastPayrollAsync(first);
            Assert.Equal(("active", "failed"), (await StatusAsync(failing), await WaitingAsync(failing)));
            Assert.Equal("disbursement:60000,recovery:-30000", await LedgerAsync(failing)); // nothing of the failed move is left
            Assert.Equal(1L, await NoticesAsync(fails.Employment));
            Assert.Equal("transferred", await StatusAsync(chained)); // the other one's loan moved in the same event
        }
        finally
        {
            await _h.ExecAsync("drop trigger zz_test_refuse_loan on hrm.loans", Ct);
            await _h.ExecAsync("drop function hrm.test_refuse_loan()", Ct);
        }

        var inSecond = await _h.ScalarAsync<Guid>("select id from hrm.loans where employment_id = $1", Ct, b);
        Assert.Equal(("active", "waiting_payroll"), (await StatusAsync(inSecond), await WaitingAsync(inSecond))); // the second company's payroll of the month is still to come

        // Its month closes without a run: no event. The daily pass takes the loan on to the third company, and tries the failed one again.
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where id = $1", Ct, second.Next.Id);
        var log = await DailyAsync();
        Assert.True(await WaitingAsync(inSecond) != "failed", log);
        Assert.Equal(("transferred", string.Empty, "transferred"), (await StatusAsync(inSecond), await WaitingAsync(inSecond), await StatusAsync(failing)));
        var inThird = await _h.ScalarAsync<Guid>("select id from hrm.loans where employment_id = $1", Ct, c);
        Assert.Equal(("active", "transfer_in:60000"), (await StatusAsync(inThird), await LedgerAsync(inThird)));
        await DailyAsync(); // again: nothing moves twice
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.loans where employment_id = $1", Ct, c));
    }

    [Fact]
    public async Task S185_review_S175b_L10_FR_XM_30_FR_KRN_AUD_01_a_first_move_that_fails_leaves_no_number_series_without_its_change_log_entry()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 60_000m, 2);
        await DisburseAsync(first, loan);
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await _h.ExecAsync("delete from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $1", Ct, second.Company);

        // The series of the second company, and those of them that are in the change log.
        async Task<(long Series, long Logged)> SeriesAsync() => (
            await _h.ScalarAsync<long>("select count(*) from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $1", Ct, second.Company),
            await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'cfg.numbering_schemes' and action = 'create' and company_id = $1 and entity_id in (select id from cfg.numbering_schemes where document_type = 'hrm.loan_no')", Ct, second.Company));

        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await Access.AccessHarness.ExecAsync(owner, $"""
                create or replace function hrm.test_refuse_first_loan() returns trigger language plpgsql as $$ begin raise exception 'test fault' using errcode = '23514'; end $$;
                create trigger zz_test_refuse_first_loan before insert on hrm.loans for each row when (new.company_id = '{second.Company}') execute function hrm.test_refuse_first_loan();
                """, Ct);
        }

        try
        {
            await LastPayrollAsync(first);
            Assert.Equal(("active", "failed"), (await StatusAsync(loan), await WaitingAsync(loan)));
            Assert.Equal((0L, 0L), await SeriesAsync()); // the series went back with the move: nothing is there that the change log does not know
        }
        finally
        {
            await _h.ExecAsync("drop trigger zz_test_refuse_first_loan on hrm.loans", Ct);
            await _h.ExecAsync("drop function hrm.test_refuse_first_loan()", Ct);
        }

        await DailyAsync();
        Assert.Equal("transferred", await StatusAsync(loan));
        Assert.Equal((1L, 1L), await SeriesAsync());
        Assert.EndsWith("-00001", await _h.ScalarAsync<string>("select loan_no from hrm.loans where transferred_from_loan_id = $1", Ct, loan), StringComparison.Ordinal);
    }

    /// <summary>Review of S1.85, N2 (R-2430): a move that gets no number says why in the job's log; the loan stays where it is.</summary>
    [Fact]
    public async Task S185_R_2430_FR_XM_30_FR_KRN_NUM_02_a_move_that_gets_no_number_names_the_reason_in_the_job_log()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 60_000m, 2);
        await DisburseAsync(first, loan);
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await _h.ExecAsync("delete from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $1", Ct, second.Company);
        await _h.ExecAsync("""
            insert into cfg.numbering_schemes (id, company_id, branch_id, document_type, pattern, reset_rule, gap_free, start_value, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), $1, null, document_type, pattern, reset_rule, gap_free, start_value, 'retired', created_at, created_by, updated_at, updated_by, 1
            from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $2 limit 1
            """, Ct, second.Company, first.Company);
        await LastPayrollAsync(first);
        Assert.Equal(("active", "failed"), (await StatusAsync(loan), await WaitingAsync(loan)));
        Assert.Contains($"{staff.Employment}: errors.numbering.no_active_scheme", await DailyAsync(), StringComparison.Ordinal);
        Assert.Equal(("active", "failed"), (await StatusAsync(loan), await WaitingAsync(loan)));

        // With a series again the next daily pass moves it (and no other test's daily job meets a loan that cannot move; R-2467).
        await _h.ExecAsync("update cfg.numbering_schemes set status = 'active' where document_type = 'hrm.loan_no' and company_id = $1", Ct, second.Company);
        await DailyAsync();
        Assert.Equal("transferred", await StatusAsync(loan));
    }

    [Fact]
    public async Task S185_review_S175b_L11_FR_XM_30_FR_KRN_NUM_06_a_busy_gap_free_counter_is_tried_again_and_never_called_a_failed_move()
    {
        var (first, second) = await GroupOfCompaniesAsync();
        var code = Code("LT");
        var type = await TypeOfAsync(first, code);
        await TypeOfAsync(second, code);
        var staff = await StaffAsync(first, Today.AddYears(-1));
        var loan = await ApplyAndApproveAsync(first, staff, type, 60_000m, 2);
        await DisburseAsync(first, loan);
        await TransferAsync(first, second, staff.Employment, first.Next.Start, "carry");
        await _h.ExecAsync("delete from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $1", Ct, second.Company);
        await _h.ExecAsync("""
            insert into cfg.numbering_schemes (id, company_id, branch_id, document_type, pattern, reset_rule, gap_free, start_value, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, null, 'hrm.loan_no', 'LN-{yyyy}-{seq:5}', 'yearly', true, 1, 'active', now(), $3, now(), $3)
            """, Ct, Guid.CreateVersion7(), second.Company, second.Payroll);

        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        Guid run;
        await using (var other = await _h.OwnerAsync(null, Ct))
        await using (var held = await other.BeginTransactionAsync(Ct))
        {
            // Somebody else has taken the next loan number of the second company and not saved yet.
            await using (var take = new NpgsqlCommand("select cfg.numbering_next(id, row_version, $2, now()) from cfg.numbering_schemes where document_type = 'hrm.loan_no' and company_id = $1", other, held))
            {
                take.Parameters.Add(new NpgsqlParameter { Value = second.Company });
                take.Parameters.Add(new NpgsqlParameter { Value = (Today > first.Next.Start ? Today : first.Next.Start).Year.ToString(System.Globalization.CultureInfo.InvariantCulture) }); // the move is never dated before the loan's last entry, today's payout (R-3220)
                Assert.Equal(1L, await take.ExecuteScalarAsync(Ct));
            }

            await LastPayrollAsync(first);
            Assert.Equal(1L, await _h.ScalarAsync<long>("""
                select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and payload ->> 'company_id' = $1 and published_at is null and attempts = 1 and last_error like '%errors.numbering.busy%'
                """, Ct, first.Company.ToString())); // the event waits for its next try

            run = await jobs.QueueAsync("hrm.loan_transfer_daily", ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
            Assert.Equal("queued", await jobs.StatusAsync(run, Ct)); // so does the daily pass

            // HR pushes the move by hand: the ordinary "try again", not a server error.
            var mover = await _h.UserAsync(Ct);
            await _h.AssignAsync(mover, await _h.RoleAsync(Ct, ["hrm.loans.read", "hrm.loans.transfer"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
            var push = await _h.PostAsync(mover, $"/api/hrm/employments/{staff.Employment}/loan-transfer", new { }, Ct);
            Assert.True(push.Status == HttpStatusCode.Conflict && push.Body.Contains("errors.numbering.busy", StringComparison.Ordinal), push.Body);

            Assert.Equal("active", await StatusAsync(loan));
            Assert.NotEqual("failed", await WaitingAsync(loan));
            Assert.Equal(0L, await NoticesAsync(staff.Employment));
            await held.RollbackAsync(Ct);
        }

        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal("succeeded", await jobs.StatusAsync(run, Ct));
        await DispatchAsync(); // the event's second try finds nothing left to do
        Assert.Equal("transferred", await StatusAsync(loan));
        Assert.Equal((0L, 1L), (await NoticesAsync(staff.Employment), await _h.ScalarAsync<long>("select count(*) from hrm.loans where transferred_from_loan_id = $1", Ct, loan)));
        Assert.EndsWith("-00001", await _h.ScalarAsync<string>("select loan_no from hrm.loans where transferred_from_loan_id = $1", Ct, loan), StringComparison.Ordinal); // no gap
        Assert.DoesNotContain(await jobs.LogsAsync(run, Ct), l => l.Contains("did not move", StringComparison.Ordinal));
    }
}
