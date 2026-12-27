using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.Compensation;

/// <summary>S1.92 (R-2656, GHR-06, FR-KRN-AUD-02): what the preview, the answer and the approver's page of a fund entry show of amounts, and to whom. Every number is FICTIONAL (AS-4).</summary>
public sealed partial class FundTests
{
    private static readonly string[] FundDesk =
        ["hrm.provident_fund_accounts.read", "hrm.provident_fund_accounts.create", "hrm.provident_fund_accounts.update", "hrm.provident_fund_ledger.read", "hrm.provident_fund_ledger.create", "hrm.provident_fund_ledger.allocate",
         "hrm.provident_fund_ledger.approve", "hrm.employments.read", "iam.maker_checker_requests.read"];

    /// <summary>A user of a role the customer made: every right over the fund, amounts only as <paramref name="salary"/> says.</summary>
    private async Task<Guid> DeskAsync(string? salary = null)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, FundDesk, [("*", "all")], salary is null ? null : [("*", "class:salary", salary)]), null, _h.Today.AddDays(-2), null, Ct);
        return user;
    }

    private Task<long> LoggedAsync(Guid user, Guid about) => _h.ScalarAsync<long>(
        "select count(*) from aud.access_log where entity_type = 'hrm.provident_fund_ledger' and entity_id = $2 and actor_user_id = $1 and action = 'view' and 'amount' = any(fields)", Ct, user, about);

    private Task<int> RowsLoggedAsync(Guid user, Guid about) => _h.ScalarAsync<int>(
        "select row_count from aud.access_log where entity_type = 'hrm.provident_fund_ledger' and entity_id = $2 and actor_user_id = $1 order by occurred_at desc limit 1", Ct, user, about);

    private async Task<(JsonElement Card, Dictionary<string, JsonElement> Details)> CardAsync(Guid user, Guid request, string list = "toDecide")
    {
        var inbox = await _h.GetAsync(user, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.True(inbox.Status == HttpStatusCode.OK, inbox.Body);
        var card = inbox.Json.GetProperty(list).EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request);
        return (card, card.GetProperty("details").EnumerateArray().ToDictionary(d => d.GetProperty("label").GetString()!, d => d, StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Requirement", "GHR-06")]
    [Trait("Requirement", "FR-KRN-AUD-02")]
    public async Task S192_R_2656_GHR_06_FR_KRN_AUD_02_a_profit_allocation_shows_amounts_person_by_person_and_every_view_that_shows_one_is_logged()
    {
        var s = await StageAsync();
        var (start, end) = (s.Rig.Period.Start, s.Rig.Period.End);
        var (one, two, gone) = (await FundedAsync(s, 1_234m, start), await FundedAsync(s, 5_678m, start), await FundedAsync(s, 4_321m, start));
        await EnterAsync(await AccountOfAsync(gone), "payout", -4_321m, end.AddDays(1));
        await _h.ExecAsync("update hrm.provident_fund_accounts set status = 'closed', closed_on = $2 where id = $1", Ct, await AccountOfAsync(gone), end.AddDays(1));
        var goneNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, gone);
        Task<Answer> Ask(Guid user, bool? preview) => _h.PostAsync(user, "/api/hrm/pf/allocations", new { companyId = s.Rig.Company, schemeCode = "test_pf", ratePercent = 10m, date = Iso(end), preview }, Ct);
        static void Bare(string body)
        {
            foreach (var amount in new[] { "1234", "5678", "4321", "123.4", "567.8", "691.2" })
            {
                Assert.DoesNotContain(amount, body, StringComparison.Ordinal);
            }
        }

        // Without a right to amounts, or with masked ones: who and how many, no figure, and nothing to log.
        var blind = await DeskAsync();
        foreach (var user in new[] { blind, await DeskAsync("masked") })
        {
            var hidden = await Ask(user, true);
            Assert.True(hidden.Status == HttpStatusCode.OK, hidden.Body);
            Bare(hidden.Body);
            Assert.Equal((2, JsonValueKind.Null, 2), (hidden.Json.GetProperty("accounts").GetInt32(), hidden.Json.GetProperty("total").ValueKind, hidden.Json.GetProperty("shares").GetArrayLength()));
            Assert.Equal(goneNo, Assert.Single(hidden.Json.GetProperty("leftOut").EnumerateArray()).GetProperty("employeeNo").GetString());
            Assert.Equal(0L, await LoggedAsync(user, s.Rig.Company));
        }

        // A right to one's own amounts opens one's own balance and share, nobody else's, and no total to subtract it from.
        var holder = await DeskAsync();
        await _h.AssignAsync(holder, await _h.RoleAsync(Ct, ["hrm.provident_fund_accounts.read", "hrm.provident_fund_ledger.read"], [("*", "own")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-2), null, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $2, row_version = row_version + 1 where id = $1", Ct, one, holder);
        var own = await Ask(holder, true);
        Assert.Equal([(one, 123.4m), (two, null)], own.Json.GetProperty("shares").EnumerateArray().Select(x => (x.GetProperty("employmentId").GetGuid(), x.GetProperty("amount").ValueKind == JsonValueKind.Null ? (decimal?)null : x.GetProperty("amount").GetDecimal()))
            .OrderByDescending(x => x.Item2 ?? -1m));
        Assert.Equal((JsonValueKind.Null, 1L, 1), (own.Json.GetProperty("total").ValueKind, await LoggedAsync(holder, s.Rig.Company), await RowsLoggedAsync(holder, s.Rig.Company)));

        // With the right: everything, and every view is written down, the shares as well as the people left out.
        var asker = await DeskAsync("read_only");
        var preview = await Ask(asker, true);
        Assert.Equal(691.2m, preview.Json.GetProperty("total").GetDecimal());
        Assert.Equal((1L, 3), (await LoggedAsync(asker, s.Rig.Company), await RowsLoggedAsync(asker, s.Rig.Company)));

        // Asked by somebody who may not see amounts: the answer and their own list hold none.
        var asked = await Ask(blind, null);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Bare(asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var (mine, ownLines) = await CardAsync(blind, request, "mine");
        Bare(mine.ToString());
        Assert.Equal("hrm.pay.change.detail.amount_hidden", ownLines["hrm.fund.entry.detail.amount"].GetProperty("text").GetString());
        Assert.Equal(0L, await LoggedAsync(blind, s.Rig.Company));

        // The approver's page: without the right no figure, and the request says at once that they cannot decide it; so does the holder's, whose own amount alone gives nothing away.
        foreach (var user in new[] { await DeskAsync(), holder })
        {
            var before = await LoggedAsync(user, s.Rig.Company);
            var (card, lines) = await CardAsync(user, request);
            Bare(card.ToString());
            Assert.Equal((false, "errors.hrm.fund.approver_cannot_see_amounts"), (card.GetProperty("canApprove").GetBoolean(), card.GetProperty("approveProblem").GetString()));
            Assert.Contains(goneNo, lines["hrm.fund.entry.detail.left_out"].GetProperty("items")[0].GetString(), StringComparison.Ordinal);
            Assert.Equal(before, await LoggedAsync(user, s.Rig.Company));
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "unseen" }, Ct)).Status);
        }

        // With the right: the total and the balances, one entry for each time the page is read.
        var approver = await DeskAsync("read_only");
        for (var look = 1L; look <= 2L; look++)
        {
            var (card, lines) = await CardAsync(approver, request);
            Assert.True(card.GetProperty("canApprove").GetBoolean(), card.ToString());
            Assert.StartsWith("691.2", lines["hrm.fund.entry.detail.amount"].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Contains("4321", lines["hrm.fund.entry.detail.left_out"].GetProperty("items")[0].GetString(), StringComparison.Ordinal);
            Assert.Equal((look, 3), (await LoggedAsync(approver, s.Rig.Company), await RowsLoggedAsync(approver, s.Rig.Company)));
        }

        var agreed = await _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        Assert.Equal((1_357.4m, 6_245.8m), (await BalanceAsync(await AccountOfAsync(one)), await BalanceAsync(await AccountOfAsync(two))));
    }

    [Fact]
    [Trait("Requirement", "GHR-06")]
    [Trait("Requirement", "FR-KRN-AUD-02")]
    public async Task S192_R_2656_GHR_06_FR_KRN_AUD_02_a_withdrawal_waiting_for_approval_shows_its_amount_only_to_who_may_see_it_and_names_the_account_in_the_log()
    {
        var s = await StageAsync();
        var account = await AccountOfAsync(await FundedAsync(s, 9_000m, s.Rig.Period.Start));
        var asked = await _h.PostAsync(await DeskAsync("read_only"), $"/api/hrm/pf/accounts/{account}/entries", new { kind = "withdrawal", amount = 7_531m, date = Iso(s.Rig.Period.End), reason = "TEST" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();

        var blind = await DeskAsync();
        var (hidden, _) = await CardAsync(blind, request);
        Assert.DoesNotContain("7531", hidden.ToString(), StringComparison.Ordinal);
        Assert.False(hidden.GetProperty("canApprove").GetBoolean());
        Assert.Equal(0L, await LoggedAsync(blind, account));

        var approver = await DeskAsync("read_only");
        var (_, lines) = await CardAsync(approver, request);
        Assert.StartsWith("-7531 ", lines["hrm.fund.entry.detail.amount"].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal((1L, 1), (await LoggedAsync(approver, account), await RowsLoggedAsync(approver, account)));
    }
}
