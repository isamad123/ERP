using System.Net;

namespace Erp.IntegrationTests.Settlements;

/// <summary>Medical claims of a leaver (G8, CR-236; FR-XM-29, FR-HRM-CMP-05): what is not decided, or decided and not in the settlement's run, holds the settlement up; it is never said to be paid when it is not.</summary>
public sealed partial class SettlementTests
{
    [Fact]
    public async Task FR_XM_29_FR_HRM_CMP_05_G8_a_leavers_benefit_claims_block_the_settlement_until_they_are_decided_and_in_its_run()
    {
        const string Claims = "/api/hrm/comp/benefit-claims";
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var lastDay = r.LastMonth.AddDays(19);
        var (leaver, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 60_000m);
        var component = await _h.PostAsync(r.Hr, "/api/hrm/pay-components", new
        {
            companyId = r.Company, code = SettlementRig.Code("OPD"), nameI18n = new { en = "TEST medical", ur = "ٹیسٹ طبی" }, kind = "reimbursement", payslipOrder = 90, isRecurring = false,
            version = new { validFrom = Iso(r.LastMonth.AddYears(-2)), method = "manual", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        Assert.True(component.Status == HttpStatusCode.Created, component.Body);
        var decider = await _h.UserAsync(Ct, null, "hr_admin");
        var sender = await _h.UserAsync(Ct, null, "hr_admin");
        async Task<Guid> ClaimAsync(string way, decimal amount)
        {
            var plan = await _h.PostAsync(decider, "/api/hrm/comp/benefit-plans", new
            {
                companyId = r.Company, code = SettlementRig.Code("PLAN"), name = new { en = "TEST medical", ur = "ٹیسٹ طبی" }, kind = "medical", eligibilityRule = new { conditions = Array.Empty<object>() }, coverage = new { },
                claimsPaidVia = way, claimComponentId = component.Json.GetProperty("id").GetGuid(),
            }, Ct);
            Assert.True(plan.Status == HttpStatusCode.Created, plan.Body);
            var enrolled = await _h.PostAsync(decider, "/api/hrm/comp/benefit-enrollments", new { planId = plan.Json.GetProperty("id").GetGuid(), employmentId = leaver, validFrom = Iso(r.LastMonth.AddMonths(-3)) }, Ct);
            Assert.True(enrolled.Status == HttpStatusCode.Created, enrolled.Body);
            var claim = await _h.PostAsync(sender, Claims, new { enrollmentId = enrolled.Json.GetProperty("id").GetGuid(), claimDate = Iso(lastDay.AddDays(-5)), amountClaimed = amount }, Ct);
            Assert.True(claim.Status == HttpStatusCode.Created, claim.Body);
            return claim.Json.GetProperty("id").GetGuid();
        }

        var withPay = await ClaimAsync("payroll", 1_500.50m);
        var waiting = await ClaimAsync("payment_run", 700m);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(decider, $"{Claims}/{withPay}/decide", new { decision = "approve", amountApproved = 1_500.50m }, Ct)).Status);

        // Approved in the month the person left (the rig's clock stands a month later, where the next payroll would take it, as with an expense claim).
        await _h.ExecAsync("update hrm.pay_inputs i set pay_period_id = p.id from hrm.pay_periods p where i.source_id = $1 and p.pay_group_id = $2 and p.start_date = $3", Ct, withPay, r.O.PayGroup, r.LastMonth);

        var id = await r.OpenAsync(await r.SeparationAsync(leaver, "resignation", r.LastMonth, 0, lastDay, completed: true));
        var d = await r.CalculateAsync(id);
        var items = d.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("source").GetString() == "benefit_claims").ToDictionary(i => Guid.Parse(i.GetProperty("key").GetString()!), i => i.GetProperty("id").GetGuid());
        Assert.Equal(new[] { withPay, waiting }.Order(), items.Keys.Order());
        Assert.Contains("errors.hrm.settlement.items_open", d.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));

        // Not decided yet, so no run pays it: it cannot be called recovered. The approved one is in the settlement's own run.
        var early = await r.ResolveAsync(id, items[waiting], "recovered", "TEST");
        Assert.True(early.Status == HttpStatusCode.Conflict && early.Body.Contains("errors.hrm.settlement.claim_not_in_run", StringComparison.Ordinal), early.Body);
        var paid = await r.ResolveAsync(id, items[withPay], "recovered");
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);

        // Refused at its source: it no longer holds anything up.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(decider, $"{Claims}/{waiting}/decide", new { decision = "reject", reason = "TEST not covered" }, Ct)).Status);
        await r.CalculateAsync(id);
        var run = await RunOfAsync(id);
        await r.CalculateRunAsync(run);
        Assert.Equal(1_500.50m, await _h.ScalarAsync<decimal>("select sum(l.amount) from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id where x.pay_run_id = $1 and l.component_id = $2", Ct, run, component.Json.GetProperty("id").GetGuid()));
        Assert.DoesNotContain("errors.hrm.settlement.items_open", (await r.CalculateAsync(id)).GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
    }
}
