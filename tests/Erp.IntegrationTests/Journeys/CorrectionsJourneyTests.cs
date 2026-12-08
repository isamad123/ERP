using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Journeys;

/// <summary>
/// Release 1.0 end-to-end journey 3 (e2e plan phase 3): corrections on one customer, real API, real worker jobs, real PostgreSQL. A locked run is the starting point; then a raise
/// dated back into it, an off-cycle bonus batch, a salary hold and a reopen with a second person's approval follow, each by the rules the screens use, and the money is checked by
/// hand: the arrears are paid once and only once, the original locked results never change, nobody decides their own request, a held salary is still worked out but left unpaid.
/// <b>Every number is fictional and for tests only</b> (AS-4); dates are the harness clock's in Asia/Karachi. Covers FR-HRM-PAY-06, -08, -09, -14, -15, -16, -33, FR-XM-05, -06, -26 and -32.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CorrectionsJourneyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = "/api/hrm/pay-runs";
    private static readonly decimal[] BonusAmounts = [30_000m, 55_000m];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Answer> LockLiveAsync(SettlementRig r, Guid run)
    {
        var validated = await _h.PostAsync(r.Hr, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var reviewed = await _h.PostAsync(r.Hr, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var decided = await r.DecideAsync("hrm.pay_run", run, approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        return await _h.PostAsync(r.Hr, $"{Runs}/{run}/lock", null, Ct);
    }

    private async Task DispatchAsync()
    {
        await using var rig = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 8; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    private Task<decimal> NetAsync(Guid run, Guid employment) =>
        _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private Task<string> StateAsync(Guid run) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(r.id::text || ':' || r.row_version || ':' || r.net || ':' || r.gross, ',' order by r.id), '') from hrm.pay_results r where r.pay_run_id = $1", Ct, run);

    [Fact]
    public async Task J_FR_HRM_PAY_06_08_09_14_15_16_33_FR_XM_05_FR_XM_32_a_raise_dated_back_a_bonus_a_held_salary_and_a_reopen_pay_each_amount_once_and_never_touch_a_locked_result()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var from = r.Today.AddYears(-6);
        var permanent = new[] { new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } } };
        var m0 = r.LastMonth.AddMonths(-2);
        var m1 = r.LastMonth.AddMonths(-1);
        var joined = m0.AddYears(-3);
        var (raised, _) = await r.HireAsync(joined, 100_000m);
        var (held, _) = await r.HireAsync(joined, 60_000m);

        async Task<Guid> RunOfAsync(DateOnly month)
        {
            var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, month);
            var created = await _h.PostAsync(r.Hr, Runs, new { payGroupId = r.O.PayGroup, payPeriodId = period }, Ct);
            Assert.True(created.Status == HttpStatusCode.Created, created.Body);
            return created.Json.GetProperty("id").GetGuid();
        }

        // 1. The first month is calculated, approved by a second person and locked (the company goes live with it): 100,000 and 60,000.
        var run0 = await RunOfAsync(m0);
        await r.CalculateRunAsync(run0);
        Assert.Equal(160_000m, await NetAsync(run0, raised) + await NetAsync(run0, held));
        var first = await r.LockRunAsync(run0);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var original = await StateAsync(run0);

        // 2. PAY-06, PAY-33, FR-XM-05: a raise to 110,000 dated from the first month writes one pending arrears row of 10,000 against it; the locked run is exactly as it was.
        var revised = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{raised}/compensation", new
        {
            structureId = r.Structure, validFrom = SettlementRig.Iso(m0), reasonCode = "increment", lines = new[] { new { componentId = r.Components["basic"].Id, amount = 110_000m } },
        }, Ct);
        Assert.True(revised.Status == HttpStatusCode.Created, revised.Body);
        await DispatchAsync();
        Assert.Equal("pending|10000.0000|" + run0, await _h.ScalarAsync<string>("select status || '|' || amount || '|' || original_run_id from hrm.retro_adjustments where employment_id = $1", Ct, raised));
        Assert.Equal(original, await StateAsync(run0));
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run0));

        // 3. The second month: this month's 110,000 plus the arrears line of 10,000 for the first month named by its period (by hand: 120,000); the other employee 60,000.
        var run1 = await RunOfAsync(m1);
        await r.CalculateRunAsync(run1);
        Assert.Equal(120_000m, await NetAsync(run1, raised));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id where x.pay_run_id = $1 and x.employment_id = $2 and l.period_start = $3 and l.amount = 10000", Ct, run1, raised, m0));

        // 4. PAY-09, FR-XM-32: a hold on the second employee before review; the person who holds it never releases it, a third person does; the pay is still worked out in full.
        var holder = await _h.UserAsync(Ct, null, "payroll_manager");
        var asker = await _h.UserAsync(Ct, null, "payroll_manager");
        var releaser = await _h.UserAsync(Ct, null, "payroll_manager");
        var hold = await _h.PostAsync(holder, $"{Runs}/{run1}/holds", new { employmentId = held, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        var holdId = hold.Json.GetProperty("id").GetGuid();

        // 5. PAY-15, PAY-08: a bonus batch of 50% of basic for the same period (raised 110,000 x 50% = 55,000; held 60,000 x 50% = 30,000, by hand), asked by payroll and released by a second person;
        // it makes a bonus run of its own and changes nothing in the open regular run.
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "bonus", new
        {
            bonusKind = "annual", componentCode = r.Components["bonus"].Code, basis = "percent_of_component", percent = 50, basisComponentCode = r.Components["basic"].Code, runKind = "off_cycle",
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "bonus", from, Ct, (policy, 1, permanent))).Status);
        var regularBefore = await StateAsync(run1);
        var period1 = await _h.ScalarAsync<Guid>("select pay_period_id from hrm.pay_runs where id = $1", Ct, run1);
        var input = new { policyId = policy, payPeriodId = period1, asOf = SettlementRig.Iso(m1.AddMonths(1).AddDays(-1)) };
        var preview = await _h.PostAsync(asker, "/api/hrm/bonus-batches/preview", input, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(BonusAmounts, preview.Json.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("amount").GetDecimal()).Order().ToArray());
        var asked = await _h.PostAsync(asker, "/api/hrm/bonus-batches", input, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, period1)); // nothing before the release
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(asker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Reviewed" }, Ct)).Status);
        var bonusRun = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, period1);
        await r.CalculateRunAsync(bonusRun);
        Assert.Equal(55_000m, await NetAsync(bonusRun, raised));
        Assert.Equal(30_000m, await NetAsync(bonusRun, held));
        Assert.Equal(regularBefore, await StateAsync(run1)); // the regular run took none of it

        // 6. The regular run is approved and locked; the arrears row is applied in it, once. The held employee is held, with the full amount worked out.
        var locked = await LockLiveAsync(r, run1);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal("applied", await _h.ScalarAsync<string>("select status from hrm.retro_adjustments where employment_id = $1", Ct, raised));
        Assert.Equal(run1, await _h.ScalarAsync<Guid>("select applied_in_run_id from hrm.retro_adjustments where employment_id = $1", Ct, raised));
        Assert.Equal("held", await _h.ScalarAsync<string>("select status from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run1, held));
        Assert.Equal(60_000m, await NetAsync(run1, held));
        var releaseAsked = await _h.PostAsync(asker, $"/api/hrm/salary-holds/{holdId}/release", new { reason = "Clearance done" }, Ct);
        Assert.True(releaseAsked.Status == HttpStatusCode.Accepted, releaseAsked.Body);
        var releaseRequest = releaseAsked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(holder, $"/api/iam/maker-checker-requests/{releaseRequest}/approve", new { reason = "I held it" }, Ct)).Status);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.salary_holds where id = $1", Ct, holdId));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(releaser, $"/api/iam/maker-checker-requests/{releaseRequest}/approve", new { reason = "Agreed" }, Ct)).Status);
        Assert.Equal("released", await _h.ScalarAsync<string>("select status from hrm.salary_holds where id = $1", Ct, holdId));

        // 7. PAY-14, FR-XM-32, PAY-16: the second run is reopened by one payroll manager and a different one approves; the arrears go back to pending, the run is worked out again and
        // locked again, and the arrears are applied once: the raised employee has exactly one arrears line in all, the first month's locked results are still as they were.
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var reopen = await _h.PostAsync(maker, $"{Runs}/{run1}/reopen", new { reason = "Wrong bonus month" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        var reopenRequest = reopen.Json.GetProperty("requestId").GetGuid();
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run1));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(maker, $"/api/iam/maker-checker-requests/{reopenRequest}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{reopenRequest}/approve", new { reason = "Agreed" }, Ct)).Status);
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run1));
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.retro_adjustments where employment_id = $1", Ct, raised)); // released by the reopen
        var again = await r.RecalculateRunAsync(run1);
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        Assert.Equal(120_000m, await NetAsync(run1, raised));
        var relocked = await LockLiveAsync(r, run1);
        Assert.True(relocked.Status == HttpStatusCode.OK, relocked.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.retro_adjustments where employment_id = $1 and status = 'applied' and applied_in_run_id = $2", Ct, raised, run1));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id where x.employment_id = $1 and l.period_start is not null", Ct, raised));
        Assert.Equal(original, await StateAsync(run0));
    }
}
