using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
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

    /// <summary>Handles the customer's waiting events until the one asked for has arrived (R-3542): the other tests of the harness leave any number of events before it.</summary>
    private async Task DispatchAsync(Func<Task<bool>> arrived)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 200 && !await arrived(); pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        Assert.True(await arrived(), "the event was not handled");
    }

    private async Task<bool> AnyAsync(string sql, params object?[] values) => await _h.ScalarAsync<long>(sql, Ct, values) > 0L;

    private static DateTimeOffset NoonOf(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5));

    private Task<Identity.Answer> MoveAsync(Guid user, Guid claim, string way, string? reason = "TEST left out of the run") => _h.PostAsync(user, $"{BenefitClaims}/{claim}/payment", new { way, reason }, Ct);

    /// <summary>What waits in payroll for a claim: period and status of each of its inputs, the cancelled one first.</summary>
    private Task<string> InputsAsync(Guid claim) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(pay_period_id || '|' || amount::numeric(19,2) || '|' || status, ',' order by status), '') from hrm.pay_inputs where source_type = 'benefit_claim' and source_id = $1", Ct, claim);

    /// <summary>Every payment line of the run marked paid in cash.</summary>
    private async Task PayInCashAsync(PaymentRig p, Guid run)
    {
        Assert.True((await p.BatchesAsync(run)).Status == HttpStatusCode.OK);
        var batch = await _h.ScalarAsync<Guid>("select id from hrm.payment_batches where pay_run_id = $1", Ct, run);
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        foreach (var line in (await _h.ScalarAsync<string>("select string_agg(id::text, ',') from hrm.payment_lines where batch_id = $1", Ct, batch)).Split(','))
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid", reference = "CASH-" + line[^4..] }, Ct)).Status);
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
        var again = (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bankBatch}/reissue", new { sameAccountReason = "The account was opened again" }, Ct)).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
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
        return await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{batch}/status-import", new { content = $"reference,status,bank_reference,reason,date\n{reference},{answer}\n", fileName = "reply.csv" }, Ct);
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

        // Nor through the sign-in of another employment of the same person (X3, R-3348).
        var second = await _h.UserAsync(Ct, null, "payroll_manager");
        await _h.ExecAsync("update hrm.employments set user_ref = $2, is_primary = false, person_id = (select person_id from hrm.employments where id = $3) where id = $1", Ct, await p.EmployeeAsync(20_000m, p.Offline("cash")), second, own);
        Assert.Contains("errors.hrm.pay.run.own_pay", (await _h.PostAsync(second, Runs, body, Ct)).Body, StringComparison.Ordinal);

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
        await DispatchAsync(async () => await AnyAsync("select count(*) from itg.accounting_events where source_type = 'hrm.benefit_claim.approved' and source_id = $1", claim)
            && await AnyAsync("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'hrm.benefit_claim.decided'", person));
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

    // ------------------------------------------------------------------ the way out for a claim whose salary does not come (R-3539)

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_27_R3539_a_claim_of_somebody_left_out_of_the_month_is_named_moved_with_a_reason_and_the_month_closes()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        var paid = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var out1 = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var out2 = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payroll");
        var later = await BenefitClaimAsync(p, plan, out1, 2_500m);
        var byRun = await BenefitClaimAsync(p, plan, out2, 700m);
        var inRun = await BenefitClaimAsync(p, plan, paid, 90m);
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
            var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            Assert.Contains("errors.hrm.benefit.claim_in_a_run", (await MoveAsync(payer, inRun, "payment_run")).Body, StringComparison.Ordinal); // a run has it: that run pays it
            var left = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { out1, out2 }, reason = "TEST paid by hand" }, Ct);
            Assert.True(left.Status == HttpStatusCode.OK, left.Body);
            await p.Rig.AskAsync(run, "recalculate", new { reason = "again", freshSnapshot = true });
            await p.Rig.RunJobsAsync();

            // Payroll is told at the validation and beside the flags: which claims, whose, no amount.
            var validated = await _h.PostAsync(payer, $"{Runs}/{run}/validate", null, Ct);
            var named = validated.Json.GetProperty("claimsLeftOut").GetProperty("items").EnumerateArray().Select(c => c.GetProperty("claimNo").GetString()).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(new[] { later, byRun }.Select(c => "BEN-" + c.ToString("N")[^8..].ToUpperInvariant()).Order(StringComparer.Ordinal), named);
            Assert.DoesNotContain("2500", validated.Json.GetProperty("claimsLeftOut").GetRawText(), StringComparison.Ordinal);
            Assert.Equal(2, (await _h.GetAsync(payer, $"{Runs}/{run}/flags", Ct)).Json.GetProperty("claimsLeftOut").GetProperty("total").GetInt32());
            await LockAsync(p, run);
            await PayInCashAsync(p, run);
            Assert.Equal("paid|payroll|paid", await StateAsync(inRun));

            // The month cannot close while they wait in it.
            var closer = await _h.UserAsync(Ct, null, "payroll_officer");
            var stuck = await _h.PostAsync(closer, $"{Runs}/{run}/close", null, Ct);
            Assert.True(stuck.Status == HttpStatusCode.Conflict && stuck.Body.Contains("errors.hrm.pay.run.pending_inputs", StringComparison.Ordinal), stuck.Body);

            // Moved with a reason, by whoever may pay claims: one to the next salary, one to a payment run. The old input is cancelled, never edited.
            Assert.Equal(HttpStatusCode.Forbidden, (await MoveAsync(p.Officer, later, "next_salary")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await MoveAsync(payer, later, "next_salary", " ")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await MoveAsync(payer, later, "outside")).Status);
            var moved = await MoveAsync(payer, later, "next_salary");
            Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
            var next = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, p.Rig.Group, p.Rig.Period.End.AddDays(1));
            Assert.Equal($"{p.Rig.Period.Id}|2500.00|cancelled,{next}|2500.00|pending", await InputsAsync(later));
            Assert.Equal("approved|payroll|pending", await StateAsync(later));

            foreach (var login in Logins) // the database holds it for every login: never to a run while its input lives
            {
                await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set paid_via = 'payment_run', pay_input_id = null, payment_moved_by = created_by where id = $1", byRun);
                await RefusedAsync(login, "ck_benefit_claims_payment", "update hrm.benefit_claims set pay_input_id = null where id = $1", byRun);
            }

            Assert.Equal(HttpStatusCode.OK, (await MoveAsync(payer, byRun, "payment_run")).Status);
            Assert.Equal($"{p.Rig.Period.Id}|700.00|cancelled", await InputsAsync(byRun));
            Assert.Contains("errors.hrm.benefit.claim_not_with_salary", (await MoveAsync(payer, byRun, "next_salary")).Body, StringComparison.Ordinal); // once
            var closed = await _h.PostAsync(closer, $"{Runs}/{run}/close", null, Ct);
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);

            // Each is paid once: with the next salary, and by the payment run.
            var regular = await p.Rig.RunAsync(next);
            var payment = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = next, kind = PayRunKinds.ExpensePayment, claimIds = new[] { byRun } }, Ct);
            Assert.True(payment.Status == HttpStatusCode.Created, payment.Body);
            _h.Clock.Advance(NoonOf(await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, next)).AddDays(1) - _h.Clock.UtcNow);
            var paying = payment.Json.GetProperty("id").GetGuid();
            await p.Rig.AskAsync(regular);
            await p.Rig.AskAsync(paying);
            await p.Rig.RunJobsAsync();
            Assert.Equal((52_500m, 30_000m, 700m), (await p.NetAsync(regular, out1), await p.NetAsync(regular, out2), await p.NetAsync(paying, out2)));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_R3539_a_claim_follows_a_change_of_the_pay_group_and_a_leaver_s_goes_to_a_payment_run_only()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var changed = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var leaver = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payroll");
        var first = await BenefitClaimAsync(p, plan, changed, 111m);
        var second = await BenefitClaimAsync(p, plan, leaver, 222m);
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");

        // A second pay group of the company with the same month: the person's group of today is asked, never the old one.
        var other = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_groups select (jsonb_populate_record(g, jsonb_build_object('id', $1::uuid, 'code', $2::text))).* from hrm.pay_groups g where g.id = $3
            """, Ct, other, PayRunRig.Code("G2"), p.Rig.Group);
        var period = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_periods select (jsonb_populate_record(x, jsonb_build_object('id', $1::uuid, 'pay_group_id', $2::uuid))).* from hrm.pay_periods x where x.id = $3
            """, Ct, period, other, p.Rig.Period.Id);
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $2 where employment_id = $1", Ct, changed, other);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(payer, first, "next_salary", "TEST changed the pay group")).Status);
        Assert.EndsWith($"{period}|111.00|pending", await InputsAsync(first), StringComparison.Ordinal);

        await _h.ExecAsync("update hrm.employments set separation_date = $2 where id = $1", Ct, leaver, p.Rig.Period.End);
        var refused = await MoveAsync(payer, second, "next_salary");
        Assert.True(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("errors.hrm.benefit.left_before_next_salary", StringComparison.Ordinal), refused.Body);
        Assert.Equal($"{p.Rig.Period.Id}|222.00|pending", await InputsAsync(second)); // nothing was done
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(payer, second, "payment_run")).Status);
        Assert.Equal("approved|payment_run|pending", await StateAsync(second));
        Assert.Contains(second.ToString(), (await _h.GetAsync(payer, $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}", Ct)).Body, StringComparison.Ordinal);

        // Nobody moves the payment of their own claim, through any employment of theirs (FR-XM-32).
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, changed, payer);
        Assert.Contains("own_claim", (await MoveAsync(payer, first, "payment_run")).Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ held, reversed, and a plan changed in between (R-3541, R-3543)

    /// <summary>A locked run of the month, paid but for one held salary that carries a benefit claim of 2,500 and an expense claim of 300. The clock stands after the month's end.</summary>
    private async Task<(Guid Run, Guid Employment, Guid Claim, Guid Expense, Guid Hold, Guid Holder, Guid Component)> HeldWithClaimsAsync(PaymentRig p)
    {
        var held = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var claim = await BenefitClaimAsync(p, await BenefitPlanAsync(p, "payroll"), held, 2_500m);
        var component = await ReimbursementComponentAsync(p);
        var expense = await ExpenseWithSalaryAsync(p, held, component, 300m);
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
        var run = await p.Rig.RunAsync();
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal(52_800m, await p.NetAsync(run, held));
        var hold = (await _h.PostAsync(holder, $"{Runs}/{run}/holds", new { employmentId = held, reason = "TEST clearance" }, Ct)).Json.GetProperty("id").GetGuid();
        await LockAsync(p, run);
        await PayInCashAsync(p, run);
        Assert.Equal(("approved|payroll|pending", "approved|pending"), (await StateAsync(claim), await ExpenseStateAsync(expense))); // the others were paid, not this one
        return (run, held, claim, expense, hold, holder, component.Id);
    }

    /// <summary>An approved expense claim whose payroll input waits for the rig's month.</summary>
    private async Task<Guid> ExpenseWithSalaryAsync(PaymentRig p, Guid employment, (Guid Id, string Code) component, decimal amount)
    {
        var expense = await ApprovedClaimAsync(p, employment, await CategoryAsync(p, component), amount, via: "payroll");
        await _h.ExecAsync("""
            with i as (insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, employment_id, $3, $4, $6, currency_code, $5, id, 'pending', now(), created_by, now(), created_by, 1 from hrm.expense_claims where id = $2 returning id)
            select 1 from i
            """, Ct, Guid.CreateVersion7(), expense, p.Rig.Period.Id, component.Id, Hrm.Contracts.Expenses.ExpenseEvents.PayInputSource, amount);
        await _h.ExecAsync("update hrm.expense_claims set pay_input_id = (select id from hrm.pay_inputs where source_id = $1) where id = $1", Ct, expense);
        return expense;
    }

    private Task<string> ExpenseStateAsync(Guid expense) => _h.ScalarAsync<string>("select status || '|' || payment_status from hrm.expense_claims where id = $1", Ct, expense);

    private Task<string> PaidByAsync(Guid claim) => _h.ScalarAsync<string>("select payment_reference from hrm.benefit_claims where id = $1", Ct, claim);

    [Fact]
    public async Task FR_HRM_CMP_05_FR_HRM_EXP_06_R3541_claims_in_a_held_salary_hear_that_the_run_which_released_it_was_paid()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");
        try
        {
            var (_, _, claim, expense, hold, holder, component) = await HeldWithClaimsAsync(p);
            await p.Rig.SettingAsync("hrm.pay.hold_release_mode", "separate_run");
            var asked = await _h.PostAsync(holder, $"/api/hrm/salary-holds/{hold}/release", new { reason = "TEST cleared", payWith = "separate_run" }, Ct);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
            var made = await _h.PostAsync(holder, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.HeldRelease, holdIds = new[] { hold }, releaseComponentId = component }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var release = made.Json.GetProperty("id").GetGuid();
            await p.Rig.AskAsync(release);
            await p.Rig.RunJobsAsync();
            await LockAsync(p, release);
            Assert.Equal("approved|payroll|pending", await StateAsync(claim));
            await PayInCashAsync(p, release);
            Assert.Equal("paid|payroll|paid", await StateAsync(claim));
            Assert.Equal("reimbursed|paid", await ExpenseStateAsync(expense));
            Assert.StartsWith("CASH-", await PaidByAsync(claim), StringComparison.Ordinal); // told by the line itself
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_HRM_EXP_06_FR_HRM_PAY_09_R3541_claims_in_a_held_salary_released_with_the_next_month_hear_that_it_was_paid()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");
        try
        {
            var (run, held, claim, expense, hold, holder, _) = await HeldWithClaimsAsync(p);
            var asked = await _h.PostAsync(holder, $"/api/hrm/salary-holds/{hold}/release", new { reason = "TEST cleared" }, Ct);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
            Assert.Equal(("approved|payroll|pending", "approved|pending"), (await StateAsync(claim), await ExpenseStateAsync(expense))); // released, not yet paid

            var next = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, p.Rig.Group, p.Rig.Period.End.AddDays(1));
            _h.Clock.Advance(NoonOf(await _h.ScalarAsync<DateOnly>("select end_date from hrm.pay_periods where id = $1", Ct, next)).AddDays(1) - _h.Clock.UtcNow);
            var regular = await p.Rig.RunAsync(next);
            await p.Rig.AskAsync(regular);
            await p.Rig.RunJobsAsync();
            Assert.Equal(50_000m, await p.NetAsync(regular, held)); // the claims came with the held month, not again
            await LockAsync(p, regular);
            await PayInCashAsync(p, regular); // its batch pays the released result of the month before as well
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and r.employment_id = $2 and l.status = 'paid' and l.amount = 52800", Ct, run, held));
            Assert.Equal(("paid|payroll|paid", "reimbursed|paid"), (await StateAsync(claim), await ExpenseStateAsync(expense)));
            Assert.StartsWith("CASH-", await PaidByAsync(claim), StringComparison.Ordinal);
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_HRM_EXP_05_R3539_the_claims_a_run_leaves_out_are_named_to_whoever_may_read_them_and_only_counted_for_others()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var (near, far) = (await p.EmployeeAsync(50_000m, p.Offline("cash")), await p.EmployeeAsync(30_000m, p.Offline("cash")));
        var unit = (Guid)(await _h.RowAsync("org.org_units", p.Rig.Company, null, Ct))["id"]!;
        await _h.ExecAsync("update hrm.employment_assignments set org_unit_id = $2 where employment_id = $1", Ct, near, unit);
        var plan = await BenefitPlanAsync(p, "payroll");
        var claim = await BenefitClaimAsync(p, plan, near, 700m);
        await BenefitClaimAsync(p, plan, far, 800m);
        var expense = await ExpenseWithSalaryAsync(p, near, await ReimbursementComponentAsync(p), 300m);
        await ExpenseWithSalaryAsync(p, far, await ReimbursementComponentAsync(p), 400m);
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
        var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            var left = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { near, far }, reason = "TEST paid by hand" }, Ct);
            Assert.True(left.Status == HttpStatusCode.OK, left.Body);
            await p.Rig.AskAsync(run, "recalculate", new { reason = "again", freshSnapshot = true });
            await p.Rig.RunJobsAsync();

            async Task<Guid> ReaderAsync(string scopeCode, params string[] rights)
            {
                var user = await _h.UserAsync(Ct);
                object scope = scopeCode == "all" ? "all" : await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { unit } }, Ct);
                await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay.run", .. rights], [("hrm.pay_runs", "all"), ("*", scope)]), null, _h.Today.AddDays(-1), null, Ct);
                return user;
            }

            string[] benefits = ["hrm.benefit_enrollments.read", "hrm.benefit_claims.read"];
            const string Expenses = "hrm.expense_claims.read";
            var expenseNo = await _h.ScalarAsync<string>("select claim_no from hrm.expense_claims where id = $1", Ct, expense);
            var benefitNo = "BEN-" + claim.ToString("N")[^8..].ToUpperInvariant();
            foreach (var (reader, seen) in new[]
                     {
                         (await ReaderAsync("unit", [Expenses, .. benefits]), new[] { benefitNo, expenseNo }), (await ReaderAsync("unit", Expenses), [expenseNo]), (await ReaderAsync("unit", benefits), [benefitNo]),
                         (await ReaderAsync("all"), []), (await ReaderAsync("unit", benefits[0]), []), // who is in a plan is not what they claim (X3)
                     })
            {
                foreach (var answer in new[] { await _h.PostAsync(reader, $"{Runs}/{run}/validate", null, Ct), await _h.GetAsync(reader, $"{Runs}/{run}/flags", Ct) })
                {
                    Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
                    var told = answer.Json.GetProperty("claimsLeftOut");
                    Assert.Equal(4, told.GetProperty("total").GetInt32());
                    Assert.Equal(seen.Order(StringComparer.Ordinal), told.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("claimNo").GetString()).Order(StringComparer.Ordinal));
                }
            }
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_R3539_a_move_that_crosses_the_calculation_answers_try_again_and_changes_nothing()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var plan = await BenefitPlanAsync(p, "payroll");
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        for (var round = 0; round < 5; round++)
        {
            var claim = await BenefitClaimAsync(p, plan, await p.EmployeeAsync(50_000m, p.Offline("cash")), 700m);
            Identity.Answer moved;
            await using (var c = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = await _h.ScalarAsync<string>("select current_database()::text", Ct) }.ConnectionString)) // what a calculation does: the change log first, then the claim's input
            {
                await c.OpenAsync(Ct);
                await using var tx = await c.BeginTransactionAsync(Ct);
                await AccessHarness.ExecAsync(c, "set local deadlock_timeout = '30s'", Ct); // so that the database stops the move, which waits longer
                await AccessHarness.ScalarAsync<int>(c, "select 1 from (select pg_advisory_xact_lock(hashtext('aud.change_log.chain'))) x", Ct);
                var asked = MoveAsync(payer, claim, "payment_run");
                while (!asked.IsCompleted && await AccessHarness.ScalarAsync<long>(c, "select count(*) from pg_locks where locktype = 'advisory' and not granted and database = (select oid from pg_database where datname = current_database())", Ct) == 0L)
                {
                    await Task.Delay(20, Ct);
                }

                await AccessHarness.ExecAsync(c, "set local lock_timeout = '5s'", Ct);
                try
                {
                    await AccessHarness.ScalarAsync<Guid>(c, "select id from hrm.pay_inputs where source_id = $1 for update", Ct, claim);
                }
                catch (Npgsql.PostgresException e) when (e.SqlState == "55P03")
                {
                    // The machine was slow and the move had looked for a deadlock before there was one: it ends in the ordinary way, and the next round tries again.
                }

                await tx.RollbackAsync(Ct);
                moved = await asked;
            }

            if (moved.Status == HttpStatusCode.OK)
            {
                continue;
            }

            Assert.True(moved.Status == HttpStatusCode.Conflict && moved.Body.Contains("errors.hrm.benefit.move_busy", StringComparison.Ordinal), $"{moved.Status} {moved.Body}");
            Assert.Equal("approved|payroll|pending", await StateAsync(claim));
            Assert.Equal(HttpStatusCode.OK, (await MoveAsync(payer, claim, "payment_run")).Status); // tried again
            Assert.Equal("approved|payment_run|pending", await StateAsync(claim));
            return;
        }

        Assert.Fail("no round made the two cross");
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_HRM_PAY_11_FR_XM_27_R3539_two_different_claims_of_a_month_are_no_duplicate_and_the_same_amount_entered_by_hand_is()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employment = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payroll");
        var (byRun, withSalary) = (await BenefitClaimAsync(p, plan, employment, 700m), await BenefitClaimAsync(p, plan, employment, 900m));
        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(payer, byRun, "payment_run")).Status);
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
        var made = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { byRun } }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var payment = made.Json.GetProperty("id").GetGuid();
            await p.Rig.AskAsync(payment);
            await p.Rig.RunJobsAsync();
            var regular = await p.Rig.RunAsync();
            await p.Rig.AskAsync(regular);
            await p.Rig.RunJobsAsync();
            Assert.Equal((700m, 50_900m), (await p.NetAsync(payment, employment), await p.NetAsync(regular, employment)));
            foreach (var run in new[] { regular, payment }) // whichever is validated first
            {
                var validated = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
                Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
            }

            // An amount entered by hand through the same component may be the claim once more: it still stops the run.
            var byHand = await _h.PostAsync(p.Rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = employment, payPeriodId = p.Rig.Period.Id, componentId = plan.Component.Id, amount = 700m, sourceType = "manual" } } }, Ct);
            Assert.True(byHand.Status == HttpStatusCode.Created, byHand.Body);
            await p.Rig.AskAsync(regular, "recalculate", new { reason = "again", freshSnapshot = true });
            await p.Rig.RunJobsAsync();
            Assert.False((await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
            Assert.Contains(PayFlags.Duplicate, (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{regular}/flags", Ct)).Json.GetProperty("items")[0].GetProperty("flags").EnumerateArray().Select(f => f.GetString()));
            Assert.Equal("approved|payroll|pending", await StateAsync(withSalary));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_27_R3543_a_reversed_salary_gives_its_claim_back_and_the_correction_pays_it_once()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employment = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payroll");
        var claim = await BenefitClaimAsync(p, plan, employment, 1_250m);
        try
        {
            _h.Clock.Advance(NoonOf(p.Rig.Period.End.AddDays(1)) - _h.Clock.UtcNow);
            var run = await p.Rig.RunAsync();
            await p.Rig.AskAsync(run);
            await p.Rig.RunJobsAsync();
            await LockAsync(p, run);
            var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);
            var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST keyed wrong" }, Ct);
            var approver = await _h.UserAsync(Ct, null, "payroll_manager");
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct)).Status);
            Assert.Equal($"{p.Rig.Period.Id}|1250.00|pending", await InputsAsync(claim));

            var correction = (await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "correction" }, Ct)).Json.GetProperty("id").GetGuid();
            await p.Rig.AskAsync(correction);
            await p.Rig.RunJobsAsync();
            Assert.Equal(31_250m, await p.NetAsync(correction, employment));
            await LockAsync(p, correction);
            await PayInCashAsync(p, run); // the first run's payment does not hold the person any more
            Assert.Equal("approved|payroll|pending", await StateAsync(claim));
            await PayInCashAsync(p, correction);
            Assert.Equal("paid|payroll|paid", await StateAsync(claim));
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    [Fact]
    public async Task FR_HRM_CMP_05_GHR_06_R3543_a_claim_keeps_the_way_of_its_approval_when_the_plan_changes_and_the_look_at_the_amounts_is_logged()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employment = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "payment_run");
        async Task ChangeAsync(string way) => Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(plan.Hr, $"/api/hrm/comp/benefit-plans/{plan.Plan}", new { claimsPaidVia = way }, Ct)).Status);
        var byRun = await BenefitClaimAsync(p, plan, employment, 100m);
        await ChangeAsync("payroll");
        var bySalary = await BenefitClaimAsync(p, plan, employment, 200m);
        await ChangeAsync("outside");
        var outside = await BenefitClaimAsync(p, plan, employment, 400m);
        await ChangeAsync("payment_run");
        Assert.Equal(["approved|payment_run|pending", "approved|payroll|pending", "approved|outside|none"], new[] { await StateAsync(byRun), await StateAsync(bySalary), await StateAsync(outside) });

        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        var waiting = $"/api/hrm/expense-payments/waiting?payGroupId={p.Rig.Group}&payPeriodId={p.Rig.Period.Id}";
        const string Looks = "select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.benefit_claims' and 'amount_approved' = any(fields)";
        Assert.Equal(0L, await _h.ScalarAsync<long>(Looks, Ct, payer));
        foreach (var way in new[] { "payment_run", "payroll" }) // whatever the plan says today
        {
            await ChangeAsync(way);
            Assert.Equal([byRun], (await _h.GetAsync(payer, waiting, Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("claimId").GetGuid()));
        }

        Assert.Equal(2L, await _h.ScalarAsync<long>(Looks, Ct, payer));
        var run = await _h.PostAsync(payer, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = PayRunKinds.ExpensePayment, claimIds = new[] { byRun } }, Ct);
        Assert.True(run.Status == HttpStatusCode.Created, run.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(payer, $"{BenefitClaims}/{outside}/paid", null, Ct)).Status); // paid outside: marked by hand, as agreed when it was approved
        Assert.EndsWith("|pending", await InputsAsync(bySalary), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_CMP_05_R3544_a_plan_paid_by_a_run_takes_no_component_that_is_taxed_with_the_month_and_an_old_component_never_stops_the_way_outside()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var plan = await BenefitPlanAsync(p, "payroll");
        var path = $"/api/hrm/comp/benefit-plans/{plan.Plan}";
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, p.Rig.Company, p.Rig.Period.Start.AddDays(-400));
        await TaxTestSupport.RuleAsync(_h, p.Rig, slab, "tax_year_start", null); // TEST ONLY: a rule that takes components flagged "taxable" with the month
        var taxed = await p.Rig.ComponentAsync("earning", 81, new { validFrom = PayRunRig.Iso(p.Rig.Period.Start.AddDays(-400)), method = "manual", proRataRule = "none", statutoryFlags = new { taxable = true } }, oneTime: true);
        var refused = await _h.PutAsync(plan.Hr, path, new { claimsPaidVia = "payment_run", claimComponentId = taxed.Id }, Ct);
        Assert.True(refused.Status == HttpStatusCode.BadRequest && refused.Body.Contains("errors.hrm.benefit.claim_component_taxed", StringComparison.Ordinal), refused.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(plan.Hr, path, new { claimComponentId = taxed.Id }, Ct)).Status); // with the salary it is taxed with the month

        await _h.ExecAsync("update hrm.pay_components set is_active = false where id = $1", Ct, taxed.Id);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(plan.Hr, path, new { claimsPaidVia = "outside" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_CMP_05_FR_XM_05_R3546_the_database_takes_no_ready_decision_deletes_nothing_and_keeps_a_finished_payment()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employment = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var plan = await BenefitPlanAsync(p, "outside");
        var claim = await BenefitClaimAsync(p, plan, employment, 500m, approved: 400m);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{BenefitClaims}/{claim}/paid", null, Ct)).Status);
        const string C = "ck_benefit_claims_payment";
        foreach (var login in Logins)
        {
            await RefusedAsync(login, C, """
                insert into hrm.benefit_claims (id, company_id, enrollment_id, claim_date, amount_claimed, amount_approved, file_ids, status, payment_status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, enrollment_id, claim_date, 1, 999, '{}', 'approved', 'none', now(), created_by, now(), created_by, 1 from hrm.benefit_claims where id = $2
                """, Guid.CreateVersion7(), claim);
            await RefusedAsync(login, C, "delete from hrm.benefit_claims where id = $1", claim);
            await RefusedAsync(login, C, "update hrm.benefit_claims set decision_reason = 'another' where id = $1", claim);
            await RefusedAsync(login, C, "update hrm.benefit_claims set decision_reason = null where id = $1", claim);
            await RefusedAsync(login, C, "update hrm.benefit_claims set paid_at = now() where id = $1", claim);
            await RefusedAsync(login, C, "update hrm.benefit_claims set payment_reference = 'another' where id = $1", claim);
        }
    }
}
