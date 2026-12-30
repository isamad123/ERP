using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Compensation;

/// <summary>Part G29 (line B130, R-3935; FR-HRM-CMP-04, FR-XM-05, FR-XM-32): the profit of one scheme and day is not shared out twice without anybody saying so.</summary>
public sealed partial class FundTests
{
    [Fact]
    [Trait("Requirement", "FR-HRM-CMP-04")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G29_B130_FR_HRM_CMP_04_profit_shared_again_for_the_same_day_is_said_when_looked_at_asked_for_and_approved_and_needs_a_reason()
    {
        var s = await StageAsync();
        var (start, end) = (s.Rig.Period.Start, s.Rig.Period.End);
        var (one, two) = (await FundedAsync(s, 1_000m, start), await FundedAsync(s, 2_000m, start));
        var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        Task<Identity.Answer> Ask(string? reason = null, bool? preview = null, DateOnly? date = null, decimal rate = 5m) =>
            _h.PostAsync(maker, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = rate, date = Iso(date ?? end), preview, reason }, Ct);
        Task<Identity.Answer> Approve(Identity.Answer asked) => _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);

        // The first time nothing is said and no reason is needed.
        Assert.Equal(0, (await Ask(preview: true)).Json.GetProperty("earlier").GetArrayLength());
        var first = await Ask();
        Assert.True(first.Status == HttpStatusCode.Accepted, first.Body);
        Assert.DoesNotContain("hrm.fund.entry.detail.earlier", (await CardAsync(checker, first.Json.GetProperty("requestId").GetGuid())).Details.Keys);
        Assert.Equal(HttpStatusCode.OK, (await Approve(first)).Status);
        var after = (await BalanceAsync(await AccountOfAsync(one)), await BalanceAsync(await AccountOfAsync(two)));
        Assert.Equal((1_050m, 2_100m), after);

        // Again: said at the look, refused without a reason, and with one it is before the eyes of whoever decides. Another day of the same scheme is no repetition.
        var look = await Ask(preview: true);
        var before = Assert.Single(look.Json.GetProperty("earlier").EnumerateArray());
        Assert.Equal(("5%", 2), (before.GetProperty("rate").GetString(), before.GetProperty("accounts").GetInt32()));
        WebAnswers.Same("fund-shared-again", look.Json);
        Assert.Equal(0, (await Ask(preview: true, date: end.AddDays(-1))).Json.GetProperty("earlier").GetArrayLength());
        foreach (var none in new[] { null, "  " })
        {
            var refused = await Ask(none);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Contains("errors.hrm.fund.shared_before", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(after, (await BalanceAsync(await AccountOfAsync(one)), await BalanceAsync(await AccountOfAsync(two))));
        var second = await Ask("The auditor found another 1 percent", rate: 1m);
        Assert.True(second.Status == HttpStatusCode.Accepted, second.Body);
        var card = (await CardAsync(checker, second.Json.GetProperty("requestId").GetGuid())).Details;
        Assert.Contains("5% (2)", Assert.Single(card["hrm.fund.entry.detail.earlier"].GetProperty("items").EnumerateArray()).GetString(), StringComparison.Ordinal);
        Assert.Equal("The auditor found another 1 percent", card["hrm.fund.entry.detail.reason"].GetProperty("text").GetString());

        // Whoever has an account in it does not approve it, by whatever employment of theirs the account is (X4, R-3892).
        var member = await _h.UserAsync(Ct, null, "payroll_manager");
        await _h.LinkSecondAsync(two, member, Ct);
        var own = await _h.PostAsync(member, $"/api/iam/maker-checker-requests/{second.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "mine too" }, Ct);
        Assert.Contains("errors.hrm.fund.own_account", own.Body, StringComparison.Ordinal);

        // Somebody shares the day once more while it waits (here by hand, as a request that crossed it would): the approval is void, not a third share in silence.
        await _h.ExecAsync("""
            insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, reference, created_at, created_by)
            select gen_random_uuid(), company_id, id, $2, 'profit', 0.01, 'hrm.pf_profit', $3, '9% x', now(), created_by from hrm.provident_fund_accounts where id = $1
            """, Ct, await AccountOfAsync(one), end, Guid.CreateVersion7());
        var crossed = await Approve(second);
        Assert.NotEqual(HttpStatusCode.OK, crossed.Status);
        Assert.Contains("errors.hrm.fund.", crossed.Body, StringComparison.Ordinal);
        Assert.Equal(2_100m, await BalanceAsync(await AccountOfAsync(two)));
    }

    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G29_B130_FR_XM_32_two_people_who_ask_at_the_same_moment_leave_one_request_waiting()
    {
        var s = await StageAsync();
        await FundedAsync(s, 1_000m, s.Rig.Period.Start);
        var makers = new[] { await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager") };
        var asked = await Task.WhenAll(makers.Select(m => _h.PostAsync(m, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = 5m, date = Iso(s.Rig.Period.End) }, Ct)));
        Assert.Equal((1, 2), (asked.Count(a => a.Status == HttpStatusCode.Accepted), asked.Count(a => a.Status == HttpStatusCode.Conflict)));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-CMP-06")]
    public async Task G29_B132_FR_HRM_CMP_06_the_entries_of_the_own_fund_are_read_by_their_person_and_by_nobody_else_without_a_right_over_them()
    {
        var s = await StageAsync();
        var (mine, theirs) = (await FundedAsync(s, 1_000m, s.Rig.Period.Start), await FundedAsync(s, 2_000m, s.Rig.Period.Start));
        var me = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, me, mine);
        var list = await _h.GetAsync(me, "/api/hrm/provident-fund-ledger", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var row = Assert.Single(list.Json.GetProperty("items").EnumerateArray());
        Assert.Equal((await AccountOfAsync(mine), 1_000m), (row.GetProperty("accountId").GetGuid(), row.GetProperty("amount").GetDecimal()));
        Assert.Equal(0, (await _h.GetAsync(me, $"/api/hrm/provident-fund-ledger?accountId={await AccountOfAsync(theirs)}", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Array, (await _h.GetAsync(me, "/api/hrm/my/provident-fund", Ct)).Json.GetProperty("accounts").ValueKind);
    }
}
