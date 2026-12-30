using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Compensation;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// The provident fund, the liability accruals and the total rewards statements of slice S1.44b (Build items 5 to 7) through the real API pipeline, the real access engine, the real pay run lock and a real PostgreSQL:
/// FR-HRM-CMP-04 (a locked run posts the employee and employer shares to the account's append-only ledger, a reopen takes them back with reversing entries, a withdrawal, an adjustment and a profit allocation take effect
/// only when a second person approves, the balance never goes below zero), FR-XM-05 and FR-XM-06 (nothing is edited, a correction is a later entry), FR-XM-32 (nobody moves or approves money of their own account),
/// FR-HRM-CMP-07 (gratuity accrual by the S1.37 calculator, a recalculation is a reversal and a new row, a kind with no rule is reported never accrued), FR-HRM-CMP-06 and GHR-06 (statements by the salary class).
/// <para><b>Every scheme, table, policy and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, tables <c>test.*</c>); none stands for any law, fund or gratuity rule (AS-4). The company's
/// dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class FundTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] BaseFlag = ["test_base"];
    private static readonly string[] WageFlag = ["test_gratuity_wage"];
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] NoSalaryRights = ["hrm.provident_fund_accounts.read", "hrm.provident_fund_ledger.read", "hrm.liability_accruals.read", "hrm.comp.rewards.read", "hrm.employments.read"];
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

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

    /// <summary>A company of its own: BASIC flagged for the fund and the gratuity wage, the two fund shares as contribution components, the test_pf scheme (10% each, TEST ONLY) and a structure.</summary>
    private sealed record Stage(PayRunRig Rig, string Tag, (Guid Id, string Code) Basic, (Guid Id, string Code) PfEe, (Guid Id, string Code) PfEr, Guid Structure);

    private async Task<Stage> StageAsync(bool gratuity = false)
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_base = true, test_gratuity_wage = true } });
        object Share() => new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, contribution = true } };
        var ee = await rig.ComponentAsync("deduction", 10, Share());
        var er = await rig.ComponentAsync("employer_contribution", 11, Share());
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (ee.Id, 10, null, null), (er.Id, 11, null, null));
        await TableAsync(rig.Company, $"test.pf_rate_{tag}", "rate", from, (null, null, null, 0.10m));
        await _h.ActivePolicyAsync(rig.Hr, rig.Company, "contribution_scheme", new
        {
            purpose = "provident_fund", provincial = false,
            @base = new { method = "components", include = BaseFlag },
            ceiling = new { method = "none" },
            employee = new { method = "rate", rateTable = $"test.pf_rate_{tag}", component = ee.Code },
            employer = new { method = "rate", rateTable = $"test.pf_rate_{tag}", component = er.Code },
            rounding = new { unit = 0.01, mode = "half_up" },
            registrationNumberRequired = false,
        }, rig.Today.AddYears(-3), Ct, "test_pf");
        if (gratuity)
        {
            var gfrom = rig.Today.AddYears(-8);
            await TableAsync(rig.Company, $"test.gratuity_cap_{tag}", "ceiling", gfrom, (null, null, 5_000_000m, null));
            var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "gratuity", new
            {
                entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Array.Empty<string>() },
                service = new { partYear = "threshold", thresholdMonths = 6, comparison = "more_than" },
                wage = new { source = "compensation", include = WageFlag },
                amount = new { method = "formula", formula = "$wage" },
                cap = new { method = "table", table = $"test.gratuity_cap_{tag}" },
                rounding = new { unit = 1, mode = "half_up" },
            }, gfrom, Ct, "test_gratuity_" + tag);
            var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "gratuity", gfrom, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }

        return new Stage(rig, tag, basic, ee, er, structure);
    }

    /// <summary>A TEST ONLY table version of the company in force from the date (rows: lower, upper, fixed amount, rate).</summary>
    private async Task TableAsync(Guid company, string code, string kind, DateOnly from, params (decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $4, '{"en": "TEST ONLY fictional fund table"}'::jsonb, $5, now(), $1, now(), $1)
            """, Ct, id, code, company, kind, from);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Lower, row.Upper, row.Fixed, row.Rate);
        }

        await tx.CommitAsync(Ct);
    }

    /// <summary>A permanent employee on a fixed basic, a salary account and a registration for the test_pf scheme.</summary>
    private async Task<Guid> EmployeeAsync(Stage s, decimal basic)
    {
        var start = s.Rig.Period.Start.AddDays(-400);
        var employment = await s.Rig.HireAsync(start);
        await s.Rig.PayAsync(employment, s.Structure, s.Rig.Period.Start.AddDays(-120), (s.Basic.Id, basic));
        var change = new { action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = Iso(start) };
        var added = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        var registered = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/statutory-registrations", new { scheme = "test_pf", isApplicable = true, validFrom = Iso(start) }, Ct);
        Assert.True(registered.Status == HttpStatusCode.Created, registered.Body);
        return employment;
    }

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

    private async Task ApproveAndLockAsync(Stage s, Guid run)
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
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    private async Task<Guid> LockedAsync(Stage s)
    {
        await GoLiveAsync(s);
        var run = await CalculatedAsync(s);
        await ApproveAndLockAsync(s, run);
        return run;
    }

    private Task<Guid> AccountOfAsync(Guid employment) => _h.ScalarAsync<Guid>("select id from hrm.provident_fund_accounts where employment_id = $1 and scheme_code = 'test_pf'", Ct, employment);

    private Task<decimal> BalanceAsync(Guid account) => _h.ScalarAsync<decimal>("select coalesce(sum(amount), 0) from hrm.provident_fund_ledger where account_id = $1", Ct, account);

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

    // ------------------------------------------------------------------ the fund: lock, ledger, reopen

    [Fact]
    public async Task FR_HRM_CMP_04_FR_XM_05_the_lock_posts_each_share_once_to_an_append_only_ledger_a_reopen_takes_them_back_and_the_new_lock_posts_again_and_the_database_refuses_edits_and_a_negative_balance()
    {
        var s = await StageAsync();
        var a = await EmployeeAsync(s, 100_000m);
        var b = await EmployeeAsync(s, 50_000m);
        var run = await LockedAsync(s);

        // By hand (TEST ONLY 10% each of the basic): A 10,000 and 10,000; B 5,000 and 5,000. The accounts were opened by the first contribution.
        var accountA = await AccountOfAsync(a);
        var accountB = await AccountOfAsync(b);
        Assert.Equal((20_000m, 10_000m), (await BalanceAsync(accountA), await BalanceAsync(accountB)));
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1 and source_type = 'hrm.pay_run:1'", Ct, run));
        Assert.Equal(10_000m, await _h.ScalarAsync<decimal>("select amount from hrm.provident_fund_ledger where account_id = $1 and kind = 'employee_contribution'", Ct, accountA));
        Assert.Equal(await _h.ScalarAsync<DateOnly>("select payment_date from hrm.pay_periods where id = $1", Ct, s.Rig.Period.Id), await _h.ScalarAsync<DateOnly>("select entry_date from hrm.provident_fund_ledger where account_id = $1 limit 1", Ct, accountA));
        Assert.Equal(await _h.ScalarAsync<string>("select currency_code from hrm.pay_runs where id = $1", Ct, run), await _h.ScalarAsync<string>("select currency_code::text from hrm.provident_fund_accounts where id = $1", Ct, accountA));

        // The posting is idempotent: asking again writes nothing (the lock was retried).
        var again = await InCustomerScopeAsync(sp => sp.GetRequiredService<IProvidentFundPosting>().PostRunAsync(run, Ct));
        Assert.Equal(0, again.Entries);
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1", Ct, run));

        // FR-XM-05, FR-XM-06 for every login: an entry is never changed or deleted, a wrong sign, a zero amount, a duplicate source and a balance below zero are refused.
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
            Assert.NotNull(await Assert.ThrowsAnyAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.provident_fund_ledger set amount = amount + 1 where account_id = $1", Ct, accountA)));
            Assert.NotNull(await Assert.ThrowsAnyAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.provident_fund_ledger where account_id = $1", Ct, accountA)));
            await RefusedAsync(login, "ck_provident_fund_ledger_balance", "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'employee_contribution', -1, now(), created_by from hrm.provident_fund_accounts where id = $1", accountB);
            await RefusedAsync(login, "ck_provident_fund_ledger_balance", "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'adjustment', 0, now(), created_by from hrm.provident_fund_accounts where id = $1", accountB);
            await RefusedAsync(login, "ck_provident_fund_ledger_balance", "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'withdrawal', -10000.0001, now(), created_by from hrm.provident_fund_accounts where id = $1", accountB);
        }

        // One entry per source and kind on an account: the same source twice is refused (a run posted twice).
        await RefusedAsync(TenantLogins.Owner, "ck_provident_fund_ledger_balance", "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'employee_contribution', 1, 'hrm.pay_run:1', $2, now(), created_by from hrm.provident_fund_accounts where id = $1", accountA, run);

        // Reopen (a second person, FR-XM-32): the run's entries are taken back by one adjustment per account; the lock again posts a new set.
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var asked = await _h.PostAsync(maker, $"{Runs}/{run}/reopen", new { reason = "The base was wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal((0m, 0m), (await BalanceAsync(accountA), await BalanceAsync(accountB)));
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1 and source_type = 'hrm.pay_run_reversal:1' and kind in ('employee_contribution', 'employer_contribution') and amount < 0", Ct, run)); // the same kinds with the opposite sign (review M3)
        Assert.Equal(8L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1", Ct, run)); // nothing was deleted
        Assert.Equal(0m, await _h.ScalarAsync<decimal>("select coalesce(sum(amount), 0) from hrm.provident_fund_ledger where account_id = $1 and kind = 'employee_contribution'", Ct, accountA)); // totals by kind net out
        // A negative contribution is allowed only as the reversal of a run or a result.
        await RefusedAsync(TenantLogins.Owner, "ck_provident_fund_ledger_balance", "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'employee_contribution', -1, 'manual', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1", accountB);

        await ApproveAndLockAsync(s, run);
        Assert.Equal((20_000m, 10_000m), (await BalanceAsync(accountA), await BalanceAsync(accountB)));
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1 and source_type = 'hrm.pay_run:2'", Ct, run));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_CMP_04_FR_XM_32_a_withdrawal_an_adjustment_and_a_profit_allocation_wait_for_a_second_person_nobody_moves_money_of_their_own_account_and_the_balance_never_goes_below_zero(bool elsewhere)
    {
        var s = await StageAsync();
        var a = await EmployeeAsync(s, 100_000m);
        var b = await EmployeeAsync(s, 50_000m);
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);

        // HR opens the accounts (the permission and the scope); a second account of the same scheme and employment is a conflict.
        var opened = await _h.PostAsync(s.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = a, schemeCode = "test_pf", openedOn = Iso(today.AddYears(-1)) }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        var accountA = opened.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = a, schemeCode = "test_pf" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct, null, "employee"), "/api/hrm/pf/accounts", new { employmentId = b, schemeCode = "test_pf" }, Ct)).Status);
        var accountB = (await _h.PostAsync(s.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = b, schemeCode = "test_pf", openedOn = Iso(today.AddYears(-1)) }, Ct)).Json.GetProperty("id").GetGuid();

        // Money enters by the lock only; here a TEST ONLY opening balance is written as the run's posting leaves it.
        foreach (var (account, amount) in new[] { (accountA, 1_000m), (accountB, 333.3333m) })
        {
            await _h.ExecAsync("insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select gen_random_uuid(), company_id, id, $3, 'employee_contribution', $2, 'test', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1", Ct, account, amount, today.AddMonths(-6));
        }

        // A withdrawal of 400: nothing changes until a second person approves; more than the balance is refused; one request at a time.
        var asked = await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "withdrawal", amount = 400m, date = Iso(today), reason = "Housing" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(1_000m, await BalanceAsync(accountA));
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal("errors.hrm.fund.request_waiting", (await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "withdrawal", amount = 100m, date = Iso(today) }, Ct)).Json.GetProperty("title").GetString());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status); // FR-XM-32
        Assert.Equal(1_000m, await BalanceAsync(accountA));
        var done = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(600m, await BalanceAsync(accountA));
        Assert.Equal(("withdrawal", -400m, "hrm.pf_request", request), await EntryAsync(accountA, "withdrawal"));
        Assert.Equal("errors.hrm.fund.exceeds_balance", (await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "withdrawal", amount = 600.0001m, date = Iso(today) }, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "adjustment", amount = 5m, date = Iso(today) }, Ct)).Status); // an adjustment names its reason
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "withdrawal", amount = -5m, date = Iso(today) }, Ct)).Status);

        // A correction is a later entry: an adjustment of +25 with its reason, approved by the other person.
        var adjust = await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "adjustment", amount = 25m, date = Iso(today), reason = "Posting error found" }, Ct);
        Assert.True(adjust.Status == HttpStatusCode.Accepted, adjust.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{adjust.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        Assert.Equal(625m, await BalanceAsync(accountA));

        // FR-XM-32: a person who holds the account never moves or approves money of it.
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        await _h.LinkAsync(a, holder, elsewhere, Ct);
        var own = await _h.PostAsync(holder, $"/api/hrm/pf/accounts/{accountA}/entries", new { kind = "withdrawal", amount = 10m, date = Iso(today), reason = "mine" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.fund.own_account"), (own.Status, own.Json.GetProperty("title").GetString()));

        // The profit allocation: the customer's own rate and date (no default); the preview writes nothing; the request waits; the approval writes one entry per account.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", date = Iso(today), preview = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = 0m, date = Iso(today), preview = true }, Ct)).Status);
        var preview = await _h.PostAsync(manager, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = 2.5m, date = Iso(today), preview = true }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        // By hand (TEST ONLY rate 2.5%): 625 -> 15.625; 333.3333 -> 8.3333325 -> 8.3333; total 23.9583.
        Assert.Equal(23.9583m, preview.Json.GetProperty("total").GetDecimal());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where kind = 'profit' and company_id = $1", Ct, s.Rig.Company));
        var allocation = await _h.PostAsync(manager, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = 2.5m, date = Iso(today), reason = "Year end" }, Ct);
        Assert.True(allocation.Status == HttpStatusCode.Accepted, allocation.Body);
        var holderApproval = await _h.PostAsync(holder, $"/api/iam/maker-checker-requests/{allocation.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "I hold one of the accounts" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, holderApproval.Status); // the holder of a paid account never approves its allocation (FR-XM-32)
        var shares = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{allocation.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(shares.Status == HttpStatusCode.OK, shares.Body);
        Assert.Equal((640.625m, 341.6666m), (await BalanceAsync(accountA), await BalanceAsync(accountB)));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where kind = 'profit' and source_type = 'hrm.pf_profit' and reference = '2.5% ' || $1 and company_id = $2", Ct, Iso(today), s.Rig.Company));

        // An account with money left cannot be closed; an emptied one can, and then takes nothing but a payout (database rule).
        Assert.Equal("errors.hrm.fund.close_balance", (await _h.PostAsync(s.Rig.Hr, $"/api/hrm/pf/accounts/{accountB}/close", new { }, Ct)).Json.GetProperty("title").GetString());
        var closeOk = await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{accountB}/close", new { }, Ct);
        Assert.NotEqual(HttpStatusCode.NoContent, closeOk.Status);
    }

    private async Task<(string Kind, decimal Amount, string? SourceType, Guid? SourceId)> EntryAsync(Guid account, string kind)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var read = new NpgsqlCommand("select kind, amount, source_type, source_id from hrm.provident_fund_ledger where account_id = $1 and kind = $2", c);
        read.Parameters.Add(new NpgsqlParameter { Value = account });
        read.Parameters.Add(new NpgsqlParameter { Value = kind });
        await using var x = await read.ExecuteReaderAsync(Ct);
        Assert.True(await x.ReadAsync(Ct));
        return (x.GetString(0), x.GetDecimal(1), x.IsDBNull(2) ? null : x.GetString(2), x.IsDBNull(3) ? null : x.GetGuid(3));
    }

    [Fact]
    public async Task FR_HRM_CMP_04_GHR_06_the_statement_closes_at_the_ledger_sum_money_needs_the_salary_class_and_the_employee_reads_only_their_own_account()
    {
        var s = await StageAsync();
        var a = await EmployeeAsync(s, 100_000m);
        var b = await EmployeeAsync(s, 50_000m);
        await LockedAsync(s);
        var accountA = await AccountOfAsync(a);
        var accountB = await AccountOfAsync(b);
        var reader = await _h.UserAsync(Ct, null, "payroll_officer");
        var statement = await _h.GetAsync(reader, $"/api/hrm/pf/accounts/{accountA}/statement?from={Iso(s.Rig.Period.Start)}", Ct); // without a start the statement is this year's, and in January the paid month is last year's (R-3220)
        Assert.True(statement.Status == HttpStatusCode.OK, statement.Body);
        Assert.True(statement.Json.GetProperty("moneyVisible").GetBoolean());
        Assert.Equal(await BalanceAsync(accountA), statement.Json.GetProperty("closing").GetDecimal());
        Assert.Equal(statement.Json.GetProperty("opening").GetDecimal() + statement.Json.GetProperty("entries").EnumerateArray().Sum(e => e.GetProperty("amount").GetDecimal()), statement.Json.GetProperty("closing").GetDecimal());
        Assert.Equal(2, statement.Json.GetProperty("entries").GetArrayLength());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.provident_fund_ledger'", Ct) > 0); // the read of money is access-logged

        // GHR-06: a reader with the permissions but without the salary class sees the account, no figure; HR without the ledger permission sees nothing.
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, NoSalaryRights, [("*", "all")]), null, DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-1), null, Ct);
        var blind = await _h.GetAsync(plain, $"/api/hrm/pf/accounts/{accountA}/statement", Ct);
        Assert.True(blind.Status == HttpStatusCode.OK, blind.Body);
        Assert.False(blind.Json.GetProperty("moneyVisible").GetBoolean());
        Assert.Equal(0, blind.Json.GetProperty("entries").GetArrayLength());
        Assert.False(blind.Body.Contains("20000", StringComparison.Ordinal));
        var accounts = await _h.GetAsync(plain, $"/api/hrm/pf/accounts?companyId={s.Rig.Company}", Ct);
        Assert.DoesNotContain("balance", accounts.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(s.Rig.Hr, $"/api/hrm/pf/accounts/{accountA}/statement", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, $"/api/hrm/pf/accounts/{Guid.CreateVersion7()}/statement", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(reader, $"/api/hrm/pf/accounts/{accountA}/statement?from=2031-02-01&until=2031-01-01", Ct)).Status);

        // The employee: their own account only (the data scope), never another's.
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $2, row_version = row_version + 1 where id = $1", Ct, a, employee);
        var mine = await _h.GetAsync(employee, "/api/hrm/my/provident-fund", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var own = Assert.Single(mine.Json.GetProperty("accounts").EnumerateArray());
        Assert.Equal(accountA, own.GetProperty("id").GetGuid());
        Assert.Equal(20_000m, own.GetProperty("balance").GetDecimal());
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(employee, $"/api/hrm/pf/accounts/{accountA}/statement", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(employee, $"/api/hrm/pf/accounts/{accountB}/statement", Ct)).Status);
        // The generated list of the ledger gives an employee no row of another person (the table is scoped by company only, so an own scope finds nothing, R-484).
        var generated = await _h.GetAsync(employee, "/api/hrm/provident-fund-ledger", Ct);
        Assert.DoesNotContain(accountB.ToString(), generated.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("5000", Erp.IntegrationTests.Web.Answers.WithoutIds(generated.Body), StringComparison.Ordinal);

        // The contract of the settlement (S1.43): balances of the employment on a date.
        var balances = await InCustomerScopeAsync(sp => sp.GetRequiredService<IProvidentFundBalances>().ForAsync([a, b], DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddYears(1), Ct));
        Assert.Equal([20_000m, 10_000m], balances.OrderByDescending(x => x.Balance).Select(x => x.Balance));
    }

    // ------------------------------------------------------------------ liabilities

    [Fact]
    public async Task FR_HRM_CMP_07_FR_XM_05_the_gratuity_is_accrued_once_a_recalculation_is_a_reversal_and_a_new_row_a_kind_without_a_rule_is_reported_and_the_event_tells_finance_the_movement()
    {
        var s = await StageAsync(gratuity: true);
        var a = await EmployeeAsync(s, 100_000m);
        var b = await EmployeeAsync(s, 50_000m);
        await LockedAsync(s);
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var period = s.Rig.Period.Id;

        // The job's work: the period has a locked regular run and no accrual yet. By hand (TEST ONLY policy): one wage per counted year, 1 counted year at the period end: A 100,000, B 50,000.
        await RunAccrualJobAsync();
        Assert.Equal((100_000m, 100_000m, 1), await RowAsync(a, "gratuity"));
        Assert.Equal((50_000m, 50_000m, 1), await RowAsync(b, "gratuity"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.liability_accruals where kind = 'leave_encashment' and pay_period_id = $1", Ct, period)); // no balance and no leave policy: nothing to accrue (S1.73b: the leave kind has a calculator since LVE-13)
        var evt = await JsonOfAsync("select payload::text from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1", period);
        Assert.Equal(150_000m, evt.GetProperty("byKind").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "gratuity").GetProperty("movement").GetDecimal());
        Assert.DoesNotContain(a.ToString(), evt.GetRawText(), StringComparison.Ordinal); // no employee in the event

        // The endpoint again changes nothing, writes no second event and reports the kind without a rule.
        var rerun = await _h.PostAsync(manager, "/api/hrm/liabilities/accrue", new { payPeriodId = period }, Ct);
        Assert.True(rerun.Status == HttpStatusCode.OK, rerun.Body);
        var gratuity = rerun.Json.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "gratuity");
        Assert.Equal((0, 0, 2), (gratuity.GetProperty("added").GetInt32(), gratuity.GetProperty("corrected").GetInt32(), gratuity.GetProperty("unchanged").GetInt32()));
        var leave = rerun.Json.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "leave_encashment");
        Assert.Equal((true, 0), (leave.GetProperty("hasCalculator").GetBoolean(), leave.GetProperty("notConfigured").GetInt32())); // S1.73b (R-1270): the leave kind has its calculator; nobody here holds leave
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1", Ct, period));

        // A recalculation of the newest period after A's pay changed: a reversal of the live row, then a new row; balance and chain stay the sum of the movements.
        await s.Rig.PayAsync(a, s.Structure, s.Rig.Period.Start, (s.Basic.Id, 120_000m));
        var corrected = await _h.PostAsync(manager, "/api/hrm/liabilities/accrue", new { payPeriodId = period, kind = "gratuity" }, Ct);
        Assert.True(corrected.Status == HttpStatusCode.OK, corrected.Body);
        Assert.Equal(1, corrected.Json.GetProperty("kinds")[0].GetProperty("corrected").GetInt32());
        var rows = await _h.ScalarAsync<string>("select string_agg(seq || ':' || movement::numeric(19,0) || ':' || balance::numeric(19,0) || ':' || (reverses_accrual_id is not null), ',' order by seq) from hrm.liability_accruals where employment_id = $1 and kind = 'gratuity'", Ct, a);
        Assert.Equal("1:100000:100000:false,2:-100000:0:true,3:120000:120000:false", rows);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1", Ct, period));
        // Every accrual batch is an event of its own and carries only what it wrote (review H2): the first 150,000, the correction A -100,000 + 120,000 = +20,000; together they add up to the liability, 170,000.
        Assert.Equal("20000,150000", await _h.ScalarAsync<string>("select string_agg(((payload -> 'byKind' -> 0 ->> 'movement')::numeric(19,0))::text, ',' order by (payload -> 'byKind' -> 0 ->> 'movement')::numeric) from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1", Ct, period));

        // FR-XM-05 for every login: rows are never changed or deleted; a wrong balance, a second live row and a second reversal are refused.
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
            Assert.NotNull(await Assert.ThrowsAnyAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.liability_accruals set movement = 1 where employment_id = $1", Ct, a)));
            Assert.NotNull(await Assert.ThrowsAnyAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.liability_accruals where employment_id = $1", Ct, a)));
            await RefusedAsync(login, "ck_liability_accruals_rules", "insert into hrm.liability_accruals (id, company_id, employment_id, pay_period_id, kind, seq, balance, movement, currency_code, basis, created_at, created_by) select gen_random_uuid(), company_id, employment_id, pay_period_id, kind, 4, 1, 1, currency_code, '{}', now(), created_by from hrm.liability_accruals where employment_id = $1 and seq = 1", a);
            await RefusedAsync(login, "ck_liability_accruals_rules", "insert into hrm.liability_accruals (id, company_id, employment_id, pay_period_id, kind, seq, balance, movement, currency_code, basis, created_at, created_by) select gen_random_uuid(), company_id, employment_id, pay_period_id, kind, 4, 240000, 120000, currency_code, '{}', now(), created_by from hrm.liability_accruals where employment_id = $1 and seq = 1", a);
        }

        // GHR-06: the list and the summary show amounts by the salary class; the summary names the kind with no rule.
        var list = await _h.GetAsync(manager, $"/api/hrm/liabilities?companyId={s.Rig.Company}&payPeriodId={period}&employmentId={a}", Ct);
        Assert.Equal(3, list.Json.GetProperty("accruals").GetArrayLength());
        Assert.Equal(1, list.Json.GetProperty("accruals").EnumerateArray().Count(r => r.GetProperty("live").GetBoolean()));
        var summary = await _h.GetAsync(manager, $"/api/hrm/liabilities/summary?companyId={s.Rig.Company}", Ct);
        Assert.Empty(summary.Json.GetProperty("kindsWithoutRule").EnumerateArray()); // S1.73b (R-1270): both kinds now have a calculator
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, NoSalaryRights, [("*", "all")]), null, DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-1), null, Ct);
        var hidden = await _h.GetAsync(plain, $"/api/hrm/liabilities?companyId={s.Rig.Company}", Ct);
        Assert.DoesNotContain("\"balance\"", hidden.Body, StringComparison.Ordinal);
        var masked = await _h.MaskedAsync(plain, Ct); // S1.93 (R-2840): a masked amount is not shown either
        foreach (var answer in new[] { await _h.GetAsync(masked, $"/api/hrm/liabilities?companyId={s.Rig.Company}", Ct), await _h.GetAsync(masked, $"/api/hrm/liabilities/summary?companyId={s.Rig.Company}", Ct) })
        {
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            Assert.DoesNotContain("\"balance\"", answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("120000", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, "/api/hrm/liabilities/accrue", new { payPeriodId = period }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(manager, "/api/hrm/liabilities/accrue", new { payPeriodId = (await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and id <> $2 limit 1", Ct, s.Rig.Group, period)) }, Ct)).Status); // no locked run in that period
    }

    /// <summary>The daily job <c>hrm.liability_accrue</c> through the real worker: queued as the job centre would and run to its end.</summary>
    private async Task RunAccrualJobAsync()
    {
        await using var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = jobs.Worker();
        await jobs.QueueAsync("hrm.liability_accrue", ct: Ct);
        await jobs.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("succeeded", await jobs.ScalarAsync<string>("select r.status from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.liability_accrue' order by r.created_at desc limit 1", Ct));
    }

    private async Task<JsonElement> JsonOfAsync(string sql, params object?[] values) => JsonDocument.Parse(await _h.ScalarAsync<string>(sql, Ct, values)).RootElement.Clone();

    private async Task<(decimal Movement, decimal Balance, int Seq)> RowAsync(Guid employment, string kind)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var read = new NpgsqlCommand("select movement, balance, seq from hrm.liability_accruals where employment_id = $1 and kind = $2 and reverses_accrual_id is null order by seq", c);
        read.Parameters.Add(new NpgsqlParameter { Value = employment });
        read.Parameters.Add(new NpgsqlParameter { Value = kind });
        await using var x = await read.ExecuteReaderAsync(Ct);
        Assert.True(await x.ReadAsync(Ct), "no accrual row");
        return (x.GetDecimal(0), x.GetDecimal(1), x.GetInt32(2));
    }

    [Fact]
    public async Task FR_HRM_CMP_04_FR_XM_27_a_result_reversed_after_the_lock_takes_its_fund_shares_back_and_a_balance_that_was_used_refuses_the_reversal()
    {
        var s = await StageAsync();
        var a = await EmployeeAsync(s, 100_000m);
        var b = await EmployeeAsync(s, 50_000m);
        var run = await LockedAsync(s);
        var accountA = await AccountOfAsync(a);
        var accountB = await AccountOfAsync(b);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, a);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");

        // Part of A's balance is withdrawn first (as a locked posting leaves it, then used): the reversal needs all of the shares back and is refused, nothing half done.
        await _h.ExecAsync("insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'withdrawal', -15000, 'test', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1", Ct, accountA);
        var refused = await _h.PostAsync(officer, $"/api/hrm/pay-results/{result}/reverse", new { reason = "Salary keyed wrong" }, Ct);
        Assert.True(refused.Status == HttpStatusCode.Accepted, refused.Body);
        var blocked = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{refused.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, blocked.Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_reversals where result_id = $1", Ct, result));
        Assert.Equal(5_000m, await BalanceAsync(accountA));

        // With the money back, the reversal takes A's shares (both kinds) out of the account and leaves B's alone.
        await _h.ExecAsync("insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select gen_random_uuid(), company_id, id, opened_on, 'adjustment', 15000, 'test', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1", Ct, accountA);
        // The refused request is still waiting (a second reversal of the result is refused while it waits); the manager approves it again now that the money is back.
        var done = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{refused.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal((0m, 10_000m), (await BalanceAsync(accountA), await BalanceAsync(accountB)));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_type = 'hrm.pay_result_reversal' and source_id = $1 and amount < 0", Ct, result));
    }

    // ------------------------------------------------------------------ total rewards

    [Fact]
    public async Task FR_HRM_CMP_06_GHR_06_the_total_rewards_statement_adds_pay_employer_shares_fund_and_liabilities_by_hand_and_needs_the_salary_class_and_scope()
    {
        var s = await StageAsync(gratuity: true);
        var a = await EmployeeAsync(s, 100_000m);
        await EmployeeAsync(s, 50_000m);
        await LockedAsync(s);
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        await RunAccrualJobAsync();
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_periods where id = $1", Ct, s.Rig.Period.Id);

        var statement = await _h.GetAsync(manager, $"/api/hrm/rewards/{a}/{year}", Ct);
        Assert.True(statement.Status == HttpStatusCode.OK, statement.Body);
        var sections = statement.Json.GetProperty("sections");
        // By hand (TEST ONLY 10% each of 100,000): gross 100,000; the employee share 10,000 is a deduction, net 90,000; the employer's 10,000 is cost; the account holds 20,000; the gratuity liability 100,000.
        var pay = sections.GetProperty("pay");
        Assert.Equal((100_000m, 10_000m, 90_000m), (pay.GetProperty("gross").GetDecimal(), pay.GetProperty("deductions").GetDecimal(), pay.GetProperty("net").GetDecimal()));
        Assert.Equal(10_000m, Assert.Single(pay.GetProperty("employer_lines").EnumerateArray()).GetProperty("amount").GetDecimal());
        var fund = Assert.Single(sections.GetProperty("provident_fund").EnumerateArray());
        Assert.Equal(("test_pf", 10_000m, 10_000m, 20_000m), (fund.GetProperty("scheme").GetString(), fund.GetProperty("employee").GetDecimal(), fund.GetProperty("employer").GetDecimal(), fund.GetProperty("closing").GetDecimal()));
        var liability = Assert.Single(sections.GetProperty("liabilities").EnumerateArray());
        Assert.Equal(("gratuity", 100_000m), (liability.GetProperty("kind").GetString(), liability.GetProperty("balance").GetDecimal()));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results'", Ct) > 0);

        // GHR-06: without the salary class the statement is refused; an employee reads their own and not another's; a bad year is invalid.
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, NoSalaryRights, [("*", "all")]), null, DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"/api/hrm/rewards/{a}/{year}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.MaskedAsync(plain, Ct), $"/api/hrm/rewards/{a}/{year}", Ct)).Status); // S1.93 (R-2840)
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(manager, $"/api/hrm/rewards/{a}/1800", Ct)).Status);
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $2, row_version = row_version + 1 where id = $1", Ct, a, employee);
        var own = await _h.GetAsync(employee, $"/api/hrm/rewards/{a}/{year}", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        Assert.Equal(100_000m, own.Json.GetProperty("sections").GetProperty("pay").GetProperty("gross").GetDecimal());
        Assert.Equal(20_000m, Assert.Single(own.Json.GetProperty("sections").GetProperty("provident_fund").EnumerateArray()).GetProperty("closing").GetDecimal()); // G1 (R-3463): the own fund was always missing here
        var other = await _h.ScalarAsync<Guid>("select id from hrm.employments where company_id = $1 and id <> $2 limit 1", Ct, s.Rig.Company, a);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(employee, $"/api/hrm/rewards/{other}/{year}", Ct)).Status);
        var mine = await _h.GetAsync(employee, "/api/hrm/my/rewards", Ct);
        Assert.Contains(year, mine.Json.GetProperty("years").EnumerateArray().Select(y => y.GetInt32()));
    }

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
