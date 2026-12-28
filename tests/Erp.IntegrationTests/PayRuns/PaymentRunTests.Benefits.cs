using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Payments;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// G8 (CR-236) through the real API pipeline, payroll job, event dispatcher and PostgreSQL: an approved claim under a benefit plan is paid the way of expense claims, once, by a payment run or with the salary
/// (FR-HRM-CMP-05, FR-XM-27, FR-XM-32), stands in the journal once and without a name, and the person is told that it was decided. TEST ONLY amounts and plans; no insurance value.
/// </summary>
public sealed partial class PaymentRunTests
{
    private const string BenefitClaims = "/api/hrm/comp/benefit-claims";

    private sealed record Benefit(Guid Plan, string Code, (Guid Id, string Code) Component, Guid Hr);

    /// <summary>A plan made by the shipped HR role, which names the component from the list the plan page gets (it may not read pay components).</summary>
    private async Task<Benefit> BenefitPlanAsync(PaymentRig p, string way, object? coverage = null)
    {
        var component = await ReimbursementComponentAsync(p);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var page = await _h.GetAsync(hr, $"/api/hrm/comp/benefit-plans?companyId={p.Rig.Company}", Ct);
        Assert.Contains(component.Id, page.Json.GetProperty("claimComponents").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()));
        var code = PayRunRig.Code("OPD");
        var made = await _h.PostAsync(hr, "/api/hrm/comp/benefit-plans", new
        {
            companyId = p.Rig.Company, code, name = new { en = "TEST medical", ur = "ٹیسٹ طبی" }, kind = "medical", eligibilityRule = new { conditions = Array.Empty<object>() }, coverage = coverage ?? new { },
            claimsPaidVia = way, claimComponentId = component.Id,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return new Benefit(made.Json.GetProperty("id").GetGuid(), code, component, hr);
    }

    /// <summary>A claim sent by the person (or HR's colleague for somebody without a sign-in) and approved by HR.</summary>
    private async Task<Guid> BenefitClaimAsync(PaymentRig p, Benefit b, Guid employment, decimal amount, decimal? approved = null, Guid? by = null)
    {
        if (await _h.ScalarAsync<long>("select count(*) from hrm.benefit_enrollments where employment_id = $1 and plan_id = $2", Ct, employment, b.Plan) == 0L)
        {
            var enrolled = await _h.PostAsync(b.Hr, "/api/hrm/comp/benefit-enrollments", new { planId = b.Plan, employmentId = employment, validFrom = PayRunRig.Iso(p.Rig.Today.AddDays(-90)) }, Ct);
            Assert.True(enrolled.Status == HttpStatusCode.Created, enrolled.Body);
        }

        var enrolment = await _h.ScalarAsync<Guid>("select id from hrm.benefit_enrollments where employment_id = $1 and plan_id = $2", Ct, employment, b.Plan);
        var made = await _h.PostAsync(by ?? await _h.UserAsync(Ct, null, "hr_admin"), BenefitClaims, new { enrollmentId = enrolment, claimDate = PayRunRig.Iso(p.Rig.Today.AddDays(-2)), amountClaimed = amount }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var claim = made.Json.GetProperty("id").GetGuid();
        var decided = await _h.PostAsync(b.Hr, $"{BenefitClaims}/{claim}/decide", new { decision = "approve", amountApproved = approved ?? amount, reason = approved is null ? null : "TEST only part of it" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        return claim;
    }

    private Task<string> StateAsync(Guid claim) => _h.ScalarAsync<string>("select status || '|' || coalesce(paid_via, '') || '|' || payment_status from hrm.benefit_claims where id = $1", Ct, claim);

    private async Task DispatchAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 5; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_27_G8_approved_benefit_claims_are_paid_once_by_a_payment_run_beside_expense_claims_and_hear_their_payment()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var banked = await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var cash = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payment_run");
        var a = await BenefitClaimAsync(p, plan, banked, 1_000m, approved: 750.25m);
        var b = await BenefitClaimAsync(p, plan, cash, 300m);
        var expense = await ApprovedClaimAsync(p, cash, await CategoryAsync(p, await ReimbursementComponentAsync(p)), 100m);
        Assert.Equal("approved|payment_run|pending", await StateAsync(a));
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");

        // The list of what waits: both kinds, with what each still pays. The benefit claim is known by its number; the patient, the reason and the papers are no part of it.
        var waiting = await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct);
        Assert.True(waiting.Status == HttpStatusCode.OK, waiting.Body);
        Assert.Equal(new Dictionary<Guid, decimal> { [a] = 750.25m, [b] = 300m, [expense] = 100m },
            waiting.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("claimId").GetGuid(), i => i.GetProperty("payable").GetDecimal()));
        Assert.DoesNotContain("TEST only part", waiting.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("patient", waiting.Body, StringComparison.OrdinalIgnoreCase);

        var body = new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { a, b, expense } };
        var created = await _h.PostAsync(payer, Runs, body, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();

        // Never in two runs, never with the salary as well, never marked paid by hand: the service refuses it, and the database whatever the login.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(payer, Runs, body, Ct)).Status);
        var byHand = await _h.PostAsync(payer, $"{BenefitClaims}/{a}/paid", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, byHand.Status);
        Assert.Contains("paid_by_payment", byHand.Body, StringComparison.Ordinal);
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where source_type = 'benefit_claim' and source_id = $1", Ct, a);
        Assert.Contains("of_benefit_claim", (await _h.PostAsync(p.Rig.Manager, $"/api/hrm/pay-inputs/{input}/cancel", null, Ct)).Body, StringComparison.Ordinal);
        var regular = await p.Rig.RunAsync();
        foreach (var login in Logins)
        {
            await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set payment_run_id = $2 where id = $1", a, regular);
            await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set status = 'paid' where id = $1", a);
            await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set amount_approved = 999 where id = $1", a);
            await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set paid_via = 'outside', payment_status = 'none' where id = $1", a);
            await RefusedAsync(login, "uq_pay_inputs_source_type_source_id_component_id", """
                insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, employment_id, pay_period_id, component_id, 1, currency_code, source_type, source_id, 'pending', now(), created_by, now(), created_by, 1 from hrm.pay_inputs where source_id = $2 limit 1
                """, Guid.CreateVersion7(), a);
        }

        await p.Rig.AskAsync(regular);
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal((50_000m, 40_000m), (await p.NetAsync(regular, banked), await p.NetAsync(regular, cash))); // the salary run takes none of it
        Assert.Equal((750.25m, 400m), (await p.NetAsync(run, banked), await p.NetAsync(run, cash)));

        await LockAsync(p, run);
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        var cashBatch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 and payment_mode = 'cash'", Ct, run);
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{cashBatch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var cashLine = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, cashBatch);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{cashLine}/mark", new { status = "paid", reference = "CASH-1" }, Ct)).Status);
        Assert.Equal("paid|payment_run|paid", await StateAsync(b));
        Assert.Equal(cashLine, await _h.ScalarAsync<Guid>("select payment_line_id from hrm.benefit_claims where id = $1 and paid_at is not null", Ct, b));
        Assert.Equal("reimbursed", await _h.ScalarAsync<string>("select status from hrm.expense_claims where id = $1", Ct, expense));

        // The bank refuses the other: the claim stays approved with a failed payment, the line is paid again and then the claim is paid.
        var bankBatch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1 and payment_mode = 'bank_transfer'", Ct, run);
        Assert.Equal(HttpStatusCode.OK, (await ReplyAsync(p, bankBatch, "failed,,Account closed,")).Status);
        Assert.Equal("approved|payment_run|failed", await StateAsync(a));
        var again = (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bankBatch}/reissue", new { }, Ct)).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        var paid = await ReplyAsync(p, again, $"paid,BK-9,,{PayRunRig.Iso(p.Rig.Today)}");
        Assert.True(paid.Json.GetProperty("runPaid").GetBoolean(), paid.Body);
        Assert.Equal("paid|payment_run|paid", await StateAsync(a));
        Assert.Equal("BK-9", await _h.ScalarAsync<string>("select payment_reference from hrm.benefit_claims where id = $1", Ct, a));
    }

    private async Task<Identity.Answer> ReplyAsync(PaymentRig p, Guid batch, string answer)
    {
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/download", null, Ct)).Status);
        var reference = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, batch);
        return await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/status-import", new { content = $"reference,status,bank_reference,reason,date\n{reference},{answer}\n", fileName = "reply.csv" }, Ct);
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_32_G8_a_cancelled_payment_run_lets_benefit_claims_go_and_nobody_makes_the_run_that_pays_their_own()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var plan = await BenefitPlanAsync(p, "payment_run");
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        var own = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, own, payer);
        var claim = await BenefitClaimAsync(p, plan, own, 120m);
        var body = new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { claim } };
        var refused = await _h.PostAsync(payer, Runs, body, Ct);
        Assert.Contains("errors.hrm.pay.run.own_pay", refused.Body, StringComparison.Ordinal);

        var other = await _h.UserAsync(Ct, null, "payroll_manager");
        var run = (await _h.PostAsync(other, Runs, body, Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(other, $"{Runs}/{run}/cancel", new { reason = "made by mistake" }, Ct)).Status);
        Assert.True(await _h.ScalarAsync<bool>("select payment_run_id is null and pay_period_id is null from hrm.benefit_claims where id = $1", Ct, claim));
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select string_agg(distinct status, ',') from hrm.pay_inputs where source_id = $1", Ct, claim));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(other, Runs, body, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_27_G8_a_benefit_claim_of_a_payroll_plan_comes_with_the_salary_stands_once_in_the_journal_and_the_person_is_told()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var person = await _h.UserAsync(Ct, null, "employee", "business_user");
        var employment = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, employment, person);
        var plan = await BenefitPlanAsync(p, "payroll");
        var claim = await BenefitClaimAsync(p, plan, employment, 2_500.50m, by: person);
        Assert.Equal("approved|payroll|pending", await StateAsync(claim));
        Assert.Equal($"{p.Rig.Period.Id}|2500.5000|pending", await _h.ScalarAsync<string>("select pay_period_id || '|' || amount || '|' || status from hrm.pay_inputs where source_type = 'benefit_claim' and source_id = $1", Ct, claim));

        // Not in the list of claims that wait for a run of their own.
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Empty((await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct)).Json.GetProperty("items").EnumerateArray());

        // The journal: one event with the plan's code and the amount, nobody's name; the notice: a number and a link, nothing of the decision.
        await DispatchAsync();
        var facts = await _h.ScalarAsync<string>("select string_agg(lines::text, '#') from itg.accounting_events where source_type = 'hrm.benefit_claim.approved' and source_id = $1", Ct, claim);
        var fact = Assert.Single(JsonDocument.Parse(facts).RootElement.GetProperty("facts").EnumerateArray());
        Assert.Equal(("benefit_claim", plan.Code, 2_500.50m), (fact.GetProperty("kind").GetString(), fact.GetProperty("key").GetString(), decimal.Parse(fact.GetProperty("amount").GetString()!, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.DoesNotContain(employment.ToString(), await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.benefit_claim.approved' and aggregate_id = $1", Ct, claim), StringComparison.Ordinal);
        var notice = await _h.ScalarAsync<string>("select title || '|' || body || '|' || link from ntf.in_app_items where user_id = $1 and event_code = 'hrm.benefit_claim.decided'", Ct, person);
        Assert.EndsWith("|/me/benefits", notice, StringComparison.Ordinal);
        Assert.Contains("BEN-", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("2,500", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("medical", notice, StringComparison.OrdinalIgnoreCase);

        // HR was told that a claim waits, by its number only; the person who sent it was not.
        const string Waits = "select count(*) from ntf.in_app_items where event_code = 'hrm.benefit_claim.submitted' and user_id = $1 and body like '%' || $2 || '%'";
        var number = "BEN-" + claim.ToString("N")[^8..].ToUpperInvariant();
        Assert.Equal(1L, await _h.ScalarAsync<long>(Waits, Ct, plan.Hr, number));
        Assert.Equal(0L, await _h.ScalarAsync<long>(Waits, Ct, person, number));
        Assert.Equal(["claim_no", "claimant", "company_id", "entered_by", "link"], JsonDocument.Parse(await _h.ScalarAsync<string>(
            "select payload::text from hrm.outbox_messages where event_type = 'hrm.benefit_claim.submitted' and aggregate_id = $1", Ct, claim)).RootElement.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));

        // It comes with the month's salary, once: a second calculation reads the same input again. (The month is over: attendance is locked after the cut-off day.)
        _h.Clock.Advance(new DateTimeOffset(p.Rig.Period.End.AddDays(1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);
        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        await p.Rig.AskAsync(run, "recalculate", new { reason = "again", freshSnapshot = true });
        await p.Rig.RunJobsAsync();
        Assert.Equal(52_500.50m, await p.NetAsync(run, employment));
        await LockAsync(p, run);
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        Assert.Equal("approved|payroll|pending", await StateAsync(claim)); // locked is not paid
        var batch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1", Ct, run);
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, batch);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid", reference = "CASH-7" }, Ct)).Status);
        Assert.Equal("paid|payroll|paid", await StateAsync(claim));
        var mine = (await _h.GetAsync(person, "/api/hrm/my/benefits", Ct)).Json.GetProperty("claims").EnumerateArray().Single();
        Assert.Equal(("paid", "paid"), (mine.GetProperty("status").GetString(), mine.GetProperty("paymentStatus").GetString()));
        _h.Clock.Reset(); // other tests share the harness
    }

    [Fact]
    public async Task FR_HRM_CMP_05_G8_a_claim_that_cannot_be_paid_with_the_salary_stays_waiting_and_says_why()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employment = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payroll");
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = null where employment_id = $1", Ct, employment);
        var enrolled = await _h.PostAsync(plan.Hr, "/api/hrm/comp/benefit-enrollments", new { planId = plan.Plan, employmentId = employment, validFrom = PayRunRig.Iso(p.Rig.Today.AddDays(-90)) }, Ct);
        var sent = await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin"), BenefitClaims, new { enrollmentId = enrolled.Json.GetProperty("id").GetGuid(), claimDate = PayRunRig.Iso(p.Rig.Today), amountClaimed = 10m }, Ct);
        var claim = sent.Json.GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(plan.Hr, $"{BenefitClaims}/{claim}/decide", new { decision = "approve", amountApproved = 10m }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.benefit.no_pay_group", refused.Body, StringComparison.Ordinal);
        Assert.Equal("submitted||none", await StateAsync(claim));
        Assert.Equal("hrm.benefit_claim.submitted", await _h.ScalarAsync<string>("select string_agg(event_type, ',') from hrm.outbox_messages where aggregate_id = $1", Ct, claim)); // that it waits, nothing of a decision
    }
}
