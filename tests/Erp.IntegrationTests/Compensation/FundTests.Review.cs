using System.Net;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Compensation;

/// <summary>The review of S1.83f (R-2650 to R-2655): what a fund that went along, or is about to, does to the profit of others, to a held salary, to currencies, to a chain of moves and to closed months. Every number is FICTIONAL (AS-4).</summary>
public sealed partial class FundTests
{
    /// <summary>An open account with money entered by hand on the day given; the employment has no payroll.</summary>
    private async Task<Guid> FundedAsync(Stage s, decimal amount, DateOnly on)
    {
        var e = await EmployeeAsync(s, 40_000m);
        await AccountAsync(s, e, amount, on);
        return e;
    }

    private async Task<Guid> AccountAsync(Stage s, Guid employment, decimal amount, DateOnly on)
    {
        var opened = await _h.PostAsync(s.Rig.Hr, "/api/hrm/pf/accounts", new { employmentId = employment, schemeCode = "test_pf", openedOn = Iso(on) }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        var account = opened.Json.GetProperty("id").GetGuid();
        if (amount != 0m)
        {
            await EnterAsync(account, "employee_contribution", amount, on);
        }

        return account;
    }

    private Task EnterAsync(Guid account, string kind, decimal amount, DateOnly on, string source = "test") => _h.ExecAsync("""
        insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
        select gen_random_uuid(), company_id, id, $2, $3, $4, $5, gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where id = $1
        """, Ct, account, on, kind, amount, source);

    private Task CloseMonthsAsync(Stage s, DateOnly until) =>
        _h.ExecAsync("update hrm.pay_periods set status = 'closed' where pay_group_id = $1 and start_date <= $2 and status <> 'closed'", Ct, s.Rig.Group, until);

    private Task<string> TransferDayAsync(Guid employment) => _h.ScalarAsync<string>(
        "select coalesce(string_agg(distinct l.entry_date::text, ','), '') from hrm.provident_fund_ledger l join hrm.provident_fund_accounts a on a.id = l.account_id where a.employment_id = $1 and l.source_type = 'hrm.provident_fund_transfer'", Ct, employment);

    /// <summary>R-2650: one person's move, or a payout, never blocks the profit of the others for a day before it; who gets nothing is named with the balance: in the preview, in the answer and to the approver.</summary>
    [Fact]
    public async Task FR_HRM_CMP_04_FR_XM_30_S183f_profit_for_a_day_before_a_move_goes_to_the_others_and_names_the_accounts_closed_since()
    {
        var (first, second) = (await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        var (start, end) = (first.Rig.Period.Start, first.Rig.Period.End);
        var (moves, stays, paidOut) = (await FundedAsync(first, 1_000m, start), await FundedAsync(first, 500m, start), await FundedAsync(first, 300m, start));
        await MoveAsync(first, second.Rig.Company, second.Rig.Group, moves);
        await CloseMonthsAsync(first, start); // nobody was paid in it
        await DailyAsync();
        Assert.Equal("closed", (await ShownAsync(first, moves)).Status);
        await EnterAsync(await AccountOfAsync(paidOut), "payout", -300m, end.AddDays(1));
        await _h.ExecAsync("update hrm.provident_fund_accounts set status = 'closed', closed_on = $2 where id = $1", Ct, await AccountOfAsync(paidOut), end.AddDays(1));

        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        object Ask(bool? preview) => new { companyId = first.Rig.Company, schemeCode = "test_pf", ratePercent = 10m, date = Iso(end), reason = "TEST year end", preview };
        async Task<string> LeftOutAsync(System.Text.Json.JsonElement answer)
        {
            var numbers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (who, e) in new[] { ("moves", moves), ("paidOut", paidOut) })
            {
                numbers[await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, e)] = who;
            }

            return string.Join(',', answer.GetProperty("leftOut").EnumerateArray().Select(x => $"{numbers[x.GetProperty("employeeNo").GetString()!]}:{x.GetProperty("balance").GetDecimal():0.##}").Order(StringComparer.Ordinal));
        }

        var preview = await _h.PostAsync(asker, "/api/hrm/pf/allocations", Ask(true), Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(50m, preview.Json.GetProperty("total").GetDecimal());
        Assert.Equal("moves:1000,paidOut:300", await LeftOutAsync(preview.Json));
        var asked = await _h.PostAsync(asker, "/api/hrm/pf/allocations", Ask(null), Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal("moves:1000,paidOut:300", await LeftOutAsync(asked.Json));

        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var inbox = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("hrm.fund.entry.detail.left_out", inbox.Body, StringComparison.Ordinal);
        Assert.Contains(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, moves), inbox.Body, StringComparison.Ordinal);
        var agreed = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        Assert.Equal((550m, 0m, 0m), (await BalanceAsync(await AccountOfAsync(stays)), await BalanceAsync(await AccountOfAsync(moves)), await BalanceAsync(await AccountOfAsync(paidOut))));
    }

    /// <summary>R-2651: a held salary, and one that was reversed and is not paid again, keep the fund where it is although the run counts as paid; a closed run takes no reversal any more, so then it moves.</summary>
    [Fact]
    public async Task FR_XM_30_FR_XM_27_S183f_the_fund_waits_while_a_salary_there_is_held_or_reversed_and_not_settled()
    {
        var (first, second) = (await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        var (held, reversed, plain, both) = (await EmployeeAsync(first, 100_000m), await EmployeeAsync(first, 60_000m), await EmployeeAsync(first, 50_000m), await EmployeeAsync(first, 40_000m));
        await AccountAsync(first, both, 300m, first.Rig.Period.Start);
        await AccountAsync(first, reversed, 700m, first.Rig.Period.Start); // so something is left after the reversal
        foreach (var e in new[] { held, reversed, plain, both })
        {
            await MoveAsync(first, second.Rig.Company, second.Rig.Group, e);
        }

        await GoLiveAsync(first);
        var run = await CalculatedAsync(first);
        async Task<Guid> HoldAsync(Guid employment)
        {
            var hold = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{run}/holds", new { employmentId = employment, reason = "TEST clearance first" }, Ct);
            Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
            return hold.Json.GetProperty("id").GetGuid();
        }

        async Task AgreedAsync(string path, object body)
        {
            var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), path, body, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var agreed = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        }

        await HoldAsync(held);
        var let = await HoldAsync(both);
        await ApproveAndLockAsync(first, run);
        await AgreedAsync($"/api/hrm/salary-holds/{let}/release", new { reason = "TEST cleared" });
        foreach (var e in new[] { reversed, both })
        {
            await AgreedAsync($"/api/hrm/pay-results/{await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, e)}/reverse", new { reason = "TEST entered twice" });
        }

        await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPaidAsync(run, first.Rig.Admin, null, Ct));
        await InCustomerScopeAsync(sp => sp.GetRequiredService<IPayRunStages>().MarkPostedAsync(run, Guid.CreateVersion7(), first.Rig.Admin, null, Ct));

        await DailyAsync();
        Assert.Equal((("active", "waiting_salary"), ("active", "waiting_salary"), "closed"), (await ShownAsync(first, held), await ShownAsync(first, reversed), (await ShownAsync(first, plain)).Status));
        Assert.Equal(("active", "waiting_salary"), await ShownAsync(first, both)); // reversed and not paid again: that is what it waits for

        // R-2658: the month is closed, so nothing pays the reversed salary any more; the hold that was on it holds nothing. A salary still held does wait.
        await CloseMonthsAsync(first, first.Rig.Period.Start);
        await DailyAsync();
        Assert.Equal((("active", "waiting_salary"), "closed", "closed"), (await ShownAsync(first, held), (await ShownAsync(first, reversed)).Status, (await ShownAsync(first, both)).Status));
        await _h.ExecAsync("update hrm.pay_runs set status = 'closed', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'closed', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        await DailyAsync();
        Assert.Equal("closed", (await ShownAsync(first, held)).Status);
        Assert.Equal((0m, 0m), (await BalanceAsync(await AccountOfAsync(held)), await BalanceAsync(await AccountOfAsync(reversed))));
    }

    /// <summary>R-2651, R-2652: a contribution its fund cannot take refuses the lock and names the employee; nothing of the lock stays.</summary>
    [Fact]
    public async Task FR_HRM_CMP_04_FR_XM_30_S183f_a_payroll_whose_contribution_the_fund_cannot_take_is_refused_in_words()
    {
        var s = await StageAsync();
        var (gone, other) = (await FundedAsync(s, 100m, s.Rig.Period.Start), await FundedAsync(s, 100m, s.Rig.Period.Start));
        await GoLiveAsync(s);
        var run = await CalculatedAsync(s);
        await _h.ExecAsync("update hrm.provident_fund_accounts set currency_code = (select code from ref.currencies where code <> currency_code order by code limit 1) where id = $1", Ct, await AccountOfAsync(other));
        async Task<(string Title, string Who)> LockAsync()
        {
            var answer = await Assert.ThrowsAnyAsync<Exception>(() => ApproveAndLockAsync(s, run));
            Assert.Contains("employees", answer.Message, StringComparison.Ordinal);
            Assert.Equal("approved", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
            var again = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, again.Status);
            return (again.Json.GetProperty("title").GetString()!, again.Json.GetProperty("employees")[0].GetString()!);
        }

        Task<string> NumberAsync(Guid e) => _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, e);
        Assert.Equal(("errors.hrm.fund.currency_differs", await NumberAsync(other)), await LockAsync());
        await _h.ExecAsync("update hrm.provident_fund_accounts a set currency_code = b.currency_code from hrm.provident_fund_accounts b where a.id = $1 and b.id = $2", Ct, await AccountOfAsync(other), await AccountOfAsync(gone));

        // As a move leaves an account (by hand here: the job never moves one while a payroll that holds the person is open).
        await EnterAsync(await AccountOfAsync(gone), "transfer_out", -100m, s.Rig.Period.End, "hrm.provident_fund_transfer");
        await _h.ExecAsync("update hrm.provident_fund_accounts set status = 'closed', closed_on = $2 where id = $1", Ct, await AccountOfAsync(gone), s.Rig.Period.End);
        var late = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.fund.moved_away", await NumberAsync(gone)), (late.Status, late.Json.GetProperty("title").GetString(), late.Json.GetProperty("employees")[0].GetString()));
        Assert.Equal(("approved", 0L), (await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run), await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger where source_id = $1", Ct, run)));
    }

    /// <summary>R-2652, R-2653, R-2654: without a pay group there it waits for the currency; after two moves the first company's balance follows to where the fund is now; an empty account asks nobody and closes.</summary>
    [Fact]
    public async Task FR_XM_30_S183f_it_waits_for_the_currency_follows_a_second_move_and_an_empty_account_only_closes()
    {
        var (first, second, third) = (await StageAsync(), await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        await SameCurrencyAsync(first, third);
        var start = first.Rig.Period.Start;
        var (unknown, chain, empty) = (await FundedAsync(first, 1_000m, start), await FundedAsync(first, 1_000m, start.AddDays(-1)), await FundedAsync(first, 0m, start));
        var there = await MoveAsync(first, second.Rig.Company, null, unknown);
        await MoveAsync(first, second.Rig.Company, second.Rig.Group, empty, service: "restart");

        // One goes on to a third company. The first is late with its payroll, so the second company's fund went along before.
        var b = await MoveOnAsync(first, second, chain, start);
        await AccountAsync(second, b, 200m, start);
        var c = await MoveOnAsync(second, third, b, first.Rig.Period.End.AddDays(1));
        await CloseMonthsAsync(second, start);
        await DailyAsync();
        Assert.Equal("transfer_in:200", await EntriesAsync(c));
        Assert.Equal("waiting_payroll", (await ShownAsync(first, chain)).Transfer);

        await CloseMonthsAsync(first, start);
        await DailyAsync();
        Assert.Equal("transfer_in:200,transfer_in:1000", string.Join(',', (await EntriesAsync(c)).Split(',').OrderBy(x => x.Length)));
        Assert.Equal("closed", (await ShownAsync(first, chain)).Status);
        Assert.Equal("employee_contribution:200,transfer_out:-200", await EntriesAsync(b)); // it never passed through the second company again

        Assert.Equal(("closed", null), await ShownAsync(first, empty));
        Assert.Equal(("active", "no_pay_group"), await ShownAsync(first, unknown));
        Assert.Equal("no_pay_group", await _h.ScalarAsync<string>("select string_agg(payload ->> 'reason', ',') from hrm.outbox_messages where event_type = 'hrm.provident_fund.transfer_waiting' and payload ->> 'company_id' = $1", Ct, first.Rig.Company.ToString()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_accounts where employment_id = $1", Ct, there));
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $2 where employment_id = $1", Ct, there, second.Rig.Group);
        await DailyAsync();
        Assert.Equal("transfer_in:1000", await EntriesAsync(there));
    }

    /// <summary>R-2655 (R-2551): a balance that goes along late stands in no closed month: on the first day that is open in both companies, and the entry says when the person moved; while there is none it waits.</summary>
    [Fact]
    public async Task FR_XM_30_FR_XM_05_S183f_a_late_move_of_the_balance_stands_on_the_first_day_open_in_both_companies()
    {
        var (first, second) = (await StageAsync(), await StageAsync());
        await SameCurrencyAsync(first, second);
        var (month, next) = (first.Rig.Period.Start, first.Rig.Period.End.AddDays(1));
        var late = await FundedAsync(first, 1_000m, month.AddDays(-20));
        var there = await MoveOnAsync(first, second, late, month); // in the new company since the first of last month
        await CloseMonthsAsync(first, month.AddDays(-1)); // the last month there: nobody was paid
        await CloseMonthsAsync(second, new DateOnly(2999, 1, 1)); // no open month in the new company at all
        await DailyAsync();
        Assert.Equal(("active", "waiting_period"), await ShownAsync(first, late));

        await _h.RowAsync("hrm.pay_periods", second.Rig.Company, new Dictionary<string, object?>
        {
            ["pay_group_id"] = second.Rig.Group, ["tax_year"] = 2990, ["period_no"] = 1, ["start_date"] = new DateOnly(2990, 1, 1), ["end_date"] = new DateOnly(2990, 1, 31), ["cut_off_date"] = new DateOnly(2990, 1, 31), ["payment_date"] = new DateOnly(2990, 1, 31), ["status"] = "open",
        }, Ct);
        await DailyAsync();
        Assert.Equal(("active", "waiting_period"), await ShownAsync(first, late)); // it has not begun

        var third = await StageAsync();
        await SameCurrencyAsync(first, third);
        var other = await FundedAsync(first, 400m, month.AddDays(-20));
        var otherThere = await MoveOnAsync(first, third, other, month);
        await CloseMonthsAsync(third, month); // last month is closed there, this one is open in both
        await DailyAsync();
        Assert.Equal((Iso(next), Iso(next)), (await TransferDayAsync(other), await TransferDayAsync(otherThere)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.provident_fund_ledger l join hrm.provident_fund_accounts a on a.id = l.account_id where a.employment_id = $1 and l.kind = 'transfer_in' and l.reference like '%, ' || $2", Ct, otherThere, Iso(month)));
        Assert.Equal(string.Empty, await TransferDayAsync(there));
    }

    /// <summary>A move with the service on the day given.</summary>
    private async Task<Guid> MoveOnAsync(Stage from, Stage to, Guid employment, DateOnly on)
    {
        var place = to.Rig.Place;
        var moved = await _h.PostAsync(from.Rig.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = to.Rig.Company, effectiveDate = Iso(on), assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", payGroupId = to.Rig.Group }, carryOver = new { service = "keep" },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        return moved.Json.GetProperty("id").GetGuid();
    }
}
