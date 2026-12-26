using System.Net;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>An expense claim paid through payroll whose result is reversed after the company paid part of it to the card issuer (slice S1.75d, review M1; FR-HRM-EXP-05, EXP-08, FR-XM-27).</summary>
public sealed partial class PayRunLockTests
{
    [Fact]
    public async Task S175d_review_M1_FR_HRM_EXP_05_08_a_reversed_result_lets_the_claim_go_without_what_the_company_already_paid_to_the_card_issuer()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var claimant = await EmployeeAsync(s, 50_000m);
        var claim = await PayrollClaimAsync(s, claimant, 640m);
        var day = s.Rig.Period.Start;
        foreach (var amount in new[] { 600m, 40m })
        {
            await _h.RowAsync("hrm.expense_claim_lines", s.Rig.Company, new Dictionary<string, object?>
            {
                ["claim_id"] = claim, ["amount"] = amount, ["approved_amount"] = amount, ["expense_date"] = day, ["original_amount"] = null, ["original_currency_code"] = null, ["exchange_rate"] = null, ["company_paid"] = false,
            }, Ct);
        }

        var run = await LockedAsync(s);
        Assert.Equal("consumed", await _h.ScalarAsync<string>("select status from hrm.pay_inputs where source_id = $1", Ct, claim));

        // The card statement comes after the lock: the pay has the money, so the transaction is only listed.
        var desk = await _h.UserAsync(Ct);
        await _h.AssignAsync(desk, await _h.RoleAsync(Ct, ["hrm.card_statements.read", "hrm.card_statements.manage"], [("*", "all")], [("*", "class:salary", "read_only")]), null, s.Rig.Today.AddDays(-1), null, Ct);
        var statement = await _h.PostAsync(desk, "/api/hrm/card-statements", new
        {
            companyId = s.Rig.Company, statementRef = PayRunRig.Code("ST"), currencyCode = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, s.Rig.Group), paidBy = "company",
            lines = new[] { new { date = PayRunRig.Iso(day), amount = 600m, employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, claimant) } },
        }, Ct);
        Assert.True(statement.Status == HttpStatusCode.Created, statement.Body);
        Assert.Equal((1, 1), (statement.Json.GetProperty("matched").GetInt32(), statement.Json.GetProperty("alreadyReimbursed").GetInt32()));

        // The result is reversed by two people: the claim waits again, and pays 40 and not the 640 the reversed pay held.
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, claimant);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "Paid the wrong way" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var done = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.False(await _h.ScalarAsync<bool>("select already_reimbursed from hrm.card_statement_lines where statement_id = $1", Ct, statement.Json.GetProperty("id").GetGuid()));
        Assert.Equal((600m, 40m), (await _h.ScalarAsync<decimal>("select company_paid_total from hrm.expense_claims where id = $1", Ct, claim),
            await _h.ScalarAsync<decimal>("select sum(amount) from hrm.pay_inputs where source_id = $1 and status = 'pending'", Ct, claim)));
    }
}
