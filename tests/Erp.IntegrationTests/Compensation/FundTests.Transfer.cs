using System.Net;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// The provident fund of somebody who moves to another company of the group (slice S1.83f; FR-XM-30, FR-HRM-CMP-04, FR-XM-05; R-2560 to R-2564): once, after the last payroll there is paid, the whole
/// balance, one journal entry in each company; what the design does not say stays with its reason for HR. Every scheme and number is FICTIONAL and for tests only (AS-4).
/// </summary>
public sealed partial class FundTests
{
    private const string Job = "hrm.fund_transfer_daily";

    private async Task<Guid> MoveAsync(Stage from, Guid company, Guid? group, Guid employment, string service = "keep")
    {
        var place = await _h.PlaceAsync(company, Ct);
        var moved = await _h.PostAsync(from.Rig.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = company, effectiveDate = Iso(from.Rig.Period.End.AddDays(1)), assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", payGroupId = group }, carryOver = new { service },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        return moved.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The daily job through the real worker; no move failed. The customer is shared by the tests of this class, so its counts are not asserted.</summary>
    private async Task DailyAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync(Job, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal("succeeded", await jobs.StatusAsync(run, Ct));
        Assert.EndsWith("moves that failed 0", await _h.ScalarAsync<string>("select message from job.run_logs where run_id = $1 and message like 'fund accounts moved%'", Ct, run), StringComparison.Ordinal);
    }

    private async Task DispatchAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 5; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    /// <summary>What the fund page of the company says of an account: its status, and why it stays after a move.</summary>
    private async Task<(string Status, string? Transfer)> ShownAsync(Stage s, Guid employment)
    {
        var page = await _h.GetAsync(s.Rig.Hr, $"/api/hrm/pf/accounts?companyId={s.Rig.Company}&employmentId={employment}", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        var row = Assert.Single(page.Json.GetProperty("accounts").EnumerateArray());
        return (row.GetProperty("status").GetString()!, row.TryGetProperty("transfer", out var t) ? t.GetString() : null);
    }

    private Task<string> EntriesAsync(Guid employment) => _h.ScalarAsync<string>(
        "select coalesce(string_agg(l.kind || ':' || trim_scale(l.amount), ',' order by l.entry_date, l.kind), '') from hrm.provident_fund_ledger l join hrm.provident_fund_accounts a on a.id = l.account_id where a.employment_id = $1", Ct, employment);

    private Task SameCurrencyAsync(Stage of, Stage stage) => _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, of.Rig.Group, stage.Rig.Group);

    [Fact]
    public async Task FR_XM_30_FR_HRM_CMP_04_FR_XM_05_S183f_the_fund_goes_along_once_when_the_last_payroll_is_paid_with_one_journal_entry_in_each_company()
    {
        var (first, second) = (await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        var employment = await EmployeeAsync(first, 100_000m);
        var stays = await EmployeeAsync(first, 50_000m);
        var next = await MoveAsync(first, second.Rig.Company, second.Rig.Group, employment);
        var run = await LockedAsync(first); // 10 percent each of 100,000 (TEST ONLY)
        Assert.Equal("employee_contribution:10000,employer_contribution:10000", await EntriesAsync(employment));

        // Locked is not enough: until the payroll is paid its payslip can be taken back, and the contribution with it.
        await DailyAsync();
        Assert.Equal(("active", "waiting_payroll"), await ShownAsync(first, employment));
        Assert.Equal(("active", null), await ShownAsync(first, stays)); // nobody else's account says anything
        var paid = await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, first.Rig.Admin, null, Ct));
        Assert.True(paid.Changed);

        await DailyAsync();
        Assert.Equal("employee_contribution:10000,employer_contribution:10000,transfer_out:-20000", await EntriesAsync(employment));
        Assert.Equal("transfer_in:20000", await EntriesAsync(next));
        Assert.Equal(("closed", null), await ShownAsync(first, employment));
        Assert.Equal(20_000m, await BalanceAsync(await AccountOfAsync(stays)) + await BalanceAsync(await AccountOfAsync(next)) - 10_000m); // 10,000 stay for the other person
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from hrm.provident_fund_ledger o join hrm.provident_fund_ledger i on i.source_id = o.source_id and i.source_type = o.source_type and i.entry_date = o.entry_date and i.amount = -o.amount
            join hrm.provident_fund_accounts a on a.id = o.account_id join hrm.provident_fund_accounts b on b.id = i.account_id
            where a.employment_id = $1 and o.kind = 'transfer_out' and i.kind = 'transfer_in' and b.employment_id = $2 and b.company_id = $3 and b.status = 'active' and a.closed_on = o.entry_date and o.entry_date >= $4
              and b.opened_on = $4 and b.scheme_code = a.scheme_code and b.currency_code = a.currency_code
            """, Ct, employment, next, second.Rig.Company, first.Rig.Period.End.AddDays(1)));

        // Each entry says when the person moved and names the employment on the other side.
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_type = 'hrm.provident_fund_transfer' and company_id in ($1, $2) and reference like '%, ' || $3", Ct,
            first.Rig.Company, second.Rig.Company, Iso(first.Rig.Period.End.AddDays(1))));

        // A run that is paid and booked would let a payslip nobody was paid for be reversed; its contribution is in the other company now, so the reversal is refused in words (R-2651).
        await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPostedAsync(run, Guid.CreateVersion7(), first.Rig.Admin, null, Ct));
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        async Task<Answer> ReverseAsync(Guid who) => await _h.PostAsync(officer, $"/api/hrm/pay-results/{await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, who)}/reverse", new { reason = "TEST keyed wrong" }, Ct);
        var refused = await ReverseAsync(employment);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.fund.moved_away"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        Assert.Equal(HttpStatusCode.Accepted, (await ReverseAsync(stays)).Status); // the other person's can

        // The job again, and the database itself, move nothing a second time.
        await DailyAsync();
        await RefusedAsync(Kernel.Infrastructure.ControlPlane.TenantLogins.Owner, "ck_provident_fund_ledger_balance", """
            insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
            select gen_random_uuid(), company_id, account_id, entry_date, kind, amount, source_type, source_id, now(), created_by from hrm.provident_fund_ledger where kind = 'transfer_in' and account_id = $1
            """, await AccountOfAsync(next));

        // Each company's journal gets its own side, once, and names no person.
        await DispatchAsync();
        Task<string> JournalAsync(Guid company) => _h.ScalarAsync<string>("select coalesce(string_agg((f ->> 'kind') || ':' || (f ->> 'key') || ':' || trim_scale((f ->> 'amount')::numeric), ','), '') from itg.accounting_events e, jsonb_array_elements(e.lines -> 'facts') f where e.company_id = $1 and e.source_type = 'hrm.provident_fund.transfer'", Ct, company);
        Assert.Equal("liability:provident_fund_transfer_out:20000", await JournalAsync(first.Rig.Company));
        Assert.Equal("liability:provident_fund_transfer_in:20000", await JournalAsync(second.Rig.Company));
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.provident_fund.transferred' and (payload::text like '%' || $1 || '%' or payload::text like '%' || $2 || '%' or payload ->> 'employeeNo' = $3)", Ct, employment.ToString(), next.ToString(), number));
    }

    [Fact]
    public async Task FR_XM_30_FR_HRM_CMP_04_S183f_what_the_design_does_not_say_stays_with_its_reason_until_HR_decides_and_nothing_is_guessed()
    {
        var (first, second, abroad) = (await StageAsync(), await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        Assert.NotEqual(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_groups a, hrm.pay_groups b where a.id = $1 and b.id = $2 and a.currency_code <> b.currency_code", Ct, first.Rig.Group, abroad.Rig.Group));
        var without = await _h.CompanyAsync(Ct); // a company with no fund at all
        await second.Rig.SettingAsync("hrm.pay.max_parallel_chunks", 1);
        var held = await _h.PutAsync(first.Rig.Admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = without, value = Array.Empty<string>(), reason = "test" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(first.Rig.Second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        var people = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var name in new[] { "restarted", "nofund", "abroad", "asked" })
        {
            var e = people[name] = await EmployeeAsync(first, 40_000m);
            var opened = await _h.PostAsync(first.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = e, schemeCode = "test_pf", openedOn = Iso(first.Rig.Period.Start) }, Ct);
            Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
            await _h.ExecAsync("""
                insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
                select gen_random_uuid(), company_id, id, opened_on, 'employee_contribution', 1000, 'test', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1
                """, Ct, opened.Json.GetProperty("id").GetGuid());
        }

        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var asked = await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{await AccountOfAsync(people["asked"])}/entries", new { kind = "withdrawal", amount = 400m, date = Iso(first.Rig.Period.End), reason = "Housing" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await MoveAsync(first, second.Rig.Company, second.Rig.Group, people["restarted"], service: "restart");
        var there = await MoveAsync(first, without, null, people["nofund"]);
        await MoveAsync(first, abroad.Rig.Company, abroad.Rig.Group, people["abroad"]);
        var askedThere = await MoveAsync(first, second.Rig.Company, second.Rig.Group, people["asked"]);
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where id = $1", Ct, first.Rig.Period.Id); // nobody was paid in it: nothing to wait for

        await DailyAsync();
        await DailyAsync();
        async Task<string?> WhyAsync(string who) => (await ShownAsync(first, people[who])).Transfer;
        Assert.Equal(["service_restarted", "no_scheme", "other_currency", "waiting_request"], new[] { await WhyAsync("restarted"), await WhyAsync("nofund"), await WhyAsync("abroad"), await WhyAsync("asked") });

        // Payroll hears once of each account a person has to decide on, not of what ends by itself; no amount and no name in it.
        Assert.Equal("no_scheme,other_currency,service_restarted", await _h.ScalarAsync<string>(
            "select string_agg(payload ->> 'reason', ',' order by payload ->> 'reason') from hrm.outbox_messages where event_type = 'hrm.provident_fund.transfer_waiting' and payload ->> 'company_id' = $1", Ct, first.Rig.Company.ToString()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.provident_fund.transfer_waiting' and payload::text ~ '1000|600'", Ct));

        // The withdrawal is decided: what is left goes along. HR opens the same fund for the person in the company that had none: that is the decision, and the balance follows.
        var agreed = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        await _h.ExecAsync("update org.companies set base_currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, first.Rig.Group, without);
        var account = await _h.PostAsync(first.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = there, schemeCode = "test_pf" }, Ct);
        Assert.True(account.Status == HttpStatusCode.Created, account.Body);
        await DailyAsync();
        Assert.Equal(("transfer_in:600", "transfer_in:1000"), (await EntriesAsync(askedThere), await EntriesAsync(there)));

        // The two that still wait keep their money, and the old account can still pay it out.
        Assert.Equal(("employee_contribution:1000", "employee_contribution:1000"), (await EntriesAsync(people["restarted"]), await EntriesAsync(people["abroad"])));
        var payout = await _h.PostAsync(manager, $"/api/hrm/pf/accounts/{await AccountOfAsync(people["restarted"])}/entries", new { kind = "payout", amount = 1_000m, date = Iso(first.Rig.Period.End), reason = "TEST left the fund" }, Ct);
        Assert.True(payout.Status == HttpStatusCode.Accepted, payout.Body);
    }
}
