using System.Net;
using System.Text.Json;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// G8 (CR-236): what a plan says about its claims (the components HR can name without a right to the list of pay components, the yearly limit), the decision with its limit and its reason, and who sees the health data of
/// a claim (FR-HRM-CMP-05, GHR-06, FR-XM-32). How a claim is paid is tested in PaymentRunTests. TEST amounts only.
/// </summary>
public sealed partial class BenefitTests
{
    private static readonly object Everybody = new { conditions = Array.Empty<object>() };

    [Fact]
    public async Task FR_HRM_CMP_05_G8_the_shipped_HR_role_names_the_components_of_a_plan_by_name_only_and_changes_it_later()
    {
        var rig = await RigAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Hr, $"/api/hrm/pay-components?companyId={rig.Company}", Ct)).Status); // no wider right (R-2944)
        var page = await _h.GetAsync(rig.Hr, $"{Plans}?companyId={rig.Company}", Ct);
        var premium = Assert.Single(page.Json.GetProperty("premiumComponents").EnumerateArray());
        Assert.Equal(rig.Premium, premium.GetProperty("id").GetGuid());
        Assert.Equal("Component deduction", premium.GetProperty("name").GetProperty("en").GetString());
        Assert.Equal(3, premium.EnumerateObject().Count()); // id, code and name: nothing of its rules
        Assert.Empty(page.Json.GetProperty("claimComponents").EnumerateArray()); // the two earnings take no one-time amount

        // Whoever only reads plans is given no list of components.
        var reader = await _h.GetAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"{Plans}?companyId={rig.Company}", Ct);
        Assert.Empty(reader.Json.GetProperty("premiumComponents").EnumerateArray());

        async Task<string> RefusedAsync(object body)
        {
            var answer = await _h.PostAsync(rig.Hr, Plans, body, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            return answer.Body;
        }

        // A premium goes through a deduction (through an earning it would be paid to the employee), and a claim the company pays needs a component that can carry it.
        Assert.Contains("premium_component_unusable", await RefusedAsync(new { companyId = rig.Company, code = Code("P"), name = new { en = "P" }, kind = "medical", eligibilityRule = Everybody, coverage = new { }, employeePremiumComponentId = rig.Basic }), StringComparison.Ordinal);
        Assert.Contains("claim_component_required", await RefusedAsync(new { companyId = rig.Company, code = Code("P"), name = new { en = "P" }, kind = "medical", eligibilityRule = Everybody, coverage = new { }, claimsPaidVia = "payroll" }), StringComparison.Ordinal);
        Assert.Contains("claim_component_unusable", await RefusedAsync(new { companyId = rig.Company, code = Code("P"), name = new { en = "P" }, kind = "medical", eligibilityRule = Everybody, coverage = new { }, claimsPaidVia = "payroll", claimComponentId = rig.Basic }), StringComparison.Ordinal);
        Assert.Contains("limit_year_missing", await RefusedAsync(new { companyId = rig.Company, code = Code("P"), name = new { en = "P" }, kind = "medical", eligibilityRule = Everybody, coverage = new { yearlyLimit = "1000" } }), StringComparison.Ordinal);

        // A change keeps what it does not name, and one made from an older version of the plan is refused.
        var plan = await PlanAsync(rig);
        var before = (await _h.GetAsync(rig.Hr, $"{Plans}?companyId={rig.Company}", Ct)).Json.GetProperty("plans").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == plan);
        Assert.Equal("outside", before.GetProperty("claimsPaidVia").GetString()); // nothing starts to be paid by itself
        var version = before.GetProperty("rowVersion").GetInt64();
        var changed = await _h.PutAsync(rig.Hr, $"{Plans}/{plan}", new { coverage = new { dependentsAllowed = true, levels = Levels, yearlyLimits = new { family = "90000" }, limitYearStartMonth = 7 }, rowVersion = version }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        var late = await _h.PutAsync(rig.Hr, $"{Plans}/{plan}", new { provider = "Somebody else", rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal(rig.Premium, await _h.ScalarAsync<Guid>("select employee_premium_component_id from hrm.benefit_plans where id = $1 and provider = 'Test insurer' and coverage->>'limitYearStartMonth' = '7'", Ct, plan));
    }

    [Fact]
    public async Task FR_HRM_CMP_05_G8_HR_approves_no_more_than_what_is_left_of_the_yearly_limit_and_two_decisions_never_use_the_same_rest()
    {
        var rig = await RigAsync();
        // The benefit year starts this month, so the claims below lie in one year or the one before.
        var plan = await PlanAsync(rig, new { yearlyLimit = "1000", limitYearStartMonth = Today.AddMonths(-1).Month });
        var employee = await _h.UserAsync(Ct, null, "employee");
        var employment = await HireAsync(rig, employee);
        var first = await EnrolAsync(rig, plan, employment, level: null!, from: Today.AddDays(-390));
        var year = new DateOnly(Today.AddMonths(-1).Year, Today.AddMonths(-1).Month, 1);

        async Task<Guid> ClaimAsync(Guid enrolment, DateOnly on, decimal amount)
        {
            var made = await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = Iso(on), amountClaimed = amount }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        Task<Identity.Answer> ApproveAsync(Guid claim, decimal amount) =>
            _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", new { decision = "approve", amountApproved = amount, reason = "TEST" }, Ct);

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(await ClaimAsync(first, year.AddDays(-1), 900m), 900m)).Status); // the last day of the year before: does not count
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(await ClaimAsync(first, year, 600.25m), 600.25m)).Status);

        // The enrolment changes (a new row): the limit is the person's in the plan, so it goes on counting.
        var second = (await _h.PostAsync(rig.Hr, $"{Enrollments}/{first}/change", new { validFrom = Iso(Today.AddDays(-1)), employeePremium = 650m }, Ct)).Json.GetProperty("id").GetGuid();
        var over = await ClaimAsync(second, Today, 500m); // it may be sent: HR approves the rest (R-3313)
        var listed = (await _h.GetAsync(rig.Hr, $"{Claims}?companyId={rig.Company}&status=submitted", Ct)).Json.GetProperty("claims").EnumerateArray().Single().GetProperty("limit");
        Assert.Equal((1_000m, 600.25m, 399.75m, Iso(year)), (listed.GetProperty("amount").GetDecimal(), listed.GetProperty("approved").GetDecimal(), listed.GetProperty("left").GetDecimal(), listed.GetProperty("from").GetString()));
        var refused = await ApproveAsync(over, 399.76m);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.benefit.over_yearly_limit", refused.Body, StringComparison.Ordinal);
        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.benefit_claims where id = $1 and amount_approved is null", Ct, over));

        // Two people decide two claims at once: only one of them gets the rest.
        var other = await ClaimAsync(second, Today, 300m);
        var both = await Task.WhenAll(ApproveAsync(over, 399.75m), ApproveAsync(other, 300m));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], both.Select(b => b.Status).Order());
        Assert.True(await _h.ScalarAsync<decimal>("select sum(c.amount_approved) from hrm.benefit_claims c join hrm.benefit_enrollments e on e.id = c.enrollment_id where e.employment_id = $1 and c.claim_date >= $2", Ct, employment, year) <= 1_000m);

        // The person sees what is left of their own; who may not see amounts is told nothing of it.
        var mine = (await _h.GetAsync(employee, "/api/hrm/my/benefits", Ct)).Json.GetProperty("enrollments").EnumerateArray().Where(e => e.TryGetProperty("limit", out _)).ToList();
        Assert.Equal(second, Assert.Single(mine).GetProperty("id").GetGuid());
        var amounts = (await _h.GetAsync(employee, "/api/hrm/my/benefits", Ct)).Json.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("amountClaimed").GetDecimal()).Order();
        Assert.Equal([300m, 500m, 600.25m, 900m], amounts); // their own amounts (they were not shown to them before)
        var masked = await _h.GetAsync(await _h.MaskedAsync(rig.Hr, Ct), $"{Claims}?companyId={rig.Company}", Ct);
        Assert.DoesNotContain("\"limit\"", masked.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_CMP_05_GHR_06_G8_a_refusal_says_why_to_the_person_and_to_nobody_whom_the_papers_are_closed_to()
    {
        var rig = await RigAsync();
        var plan = await PlanAsync(rig);
        var employee = await _h.UserAsync(Ct, null, "employee");
        var enrolment = await EnrolAsync(rig, plan, await HireAsync(rig, employee));
        var claim = (await _h.PostAsync(employee, Claims, new { enrollmentId = enrolment, claimDate = Iso(Today), amountClaimed = 80m }, Ct)).Json.GetProperty("id").GetGuid();
        const string Reason = "TEST dental work is not covered";

        foreach (var body in new object[] { new { decision = "reject" }, new { decision = "approve", amountApproved = 79m }, new { decision = "reject", reason = "  " } })
        {
            var silent = await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", body, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, silent.Status);
            Assert.Contains("reason_required", silent.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{Claims}/{claim}/decide", new { decision = "reject", reason = Reason }, Ct)).Status);
        Assert.Contains(Reason, (await _h.GetAsync(employee, "/api/hrm/my/benefits", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(Reason, (await _h.GetAsync(rig.Hr, $"{Claims}?companyId={rig.Company}", Ct)).Body, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.benefit_claims' and 'decision_reason' = any(fields)", Ct) > 0);

        // Payroll pays claims and the auditor checks them: neither is shown the reason, on the page or in the generated reads.
        foreach (var role in new[] { "payroll_officer", "payroll_manager", "auditor" })
        {
            var user = await _h.UserAsync(Ct, null, role);
            foreach (var path in new[] { $"{Claims}?companyId={rig.Company}", $"/api/hrm/benefit-claims/{claim}" })
            {
                var answer = await _h.GetAsync(user, path, Ct);
                Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
                Assert.Contains(claim.ToString(), answer.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("dental", answer.Body, StringComparison.Ordinal);
            }
        }

        // The notice says that it was decided; the change log that a reason was written, never which.
        var notice = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.benefit_claim.decided' and aggregate_id = $1", Ct, claim);
        Assert.DoesNotContain("dental", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("reject", notice, StringComparison.Ordinal);
        Assert.Equal(["claim_no", "company_id", "link", "user_id"], JsonDocument.Parse(notice).RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.change_log l where l::text like '%dental%'", Ct));
    }
}
