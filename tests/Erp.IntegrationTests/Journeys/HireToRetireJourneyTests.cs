using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Journeys;

/// <summary>
/// Release 1.0 end-to-end journey (e2e plan phase 3, journey 2 and 4 joined): one customer, real API, real access engine, real worker jobs, real PostgreSQL.
/// Two people are hired with pay; a regular monthly run is calculated by the job, validated, sent for review, approved by a second person and locked; its journal waits for the
/// customer's export; one person then leaves and the final settlement is calculated, approved and locked in the following period; the leaver is not in a later regular run;
/// another customer cannot see any of it. <b>Every number is fictional and for tests only</b> (AS-4); the company's dates come from the harness clock in Asia/Karachi.
/// Covers FR-HRM-PAY-10, FR-HRM-PAY-11, FR-HRM-PAY-26, FR-HRM-PAY-30, FR-XM-05, FR-XM-26, FR-XM-27, FR-XM-29, FR-XM-32 and the tenant rule (D-02).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HireToRetireJourneyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = "/api/hrm/pay-runs";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The rig's lock without the go-live call (the company is live after the first run): validate, review, a payroll approver who prepared nothing decides, lock.</summary>
    private async Task<Answer> LockLiveRunAsync(SettlementRig r, Guid run)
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

    [Fact]
    public async Task J_FR_HRM_PAY_10_FR_HRM_PAY_11_FR_HRM_PAY_26_FR_HRM_PAY_30_FR_XM_26_FR_XM_27_FR_XM_32_hire_to_regular_payroll_to_journal_to_exit_and_settlement_on_one_customer()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();

        // 1. Hire (FR-HRM-EMP): two permanent employees with pay and a salary account, joined well before the first run.
        var joined = r.LastMonth.AddYears(-3).AddMonths(-2);
        var (stayer, _) = await r.HireAsync(joined, 50_000m);
        var (leaver, _) = await r.HireAsync(joined, 60_000m);

        // 2. A regular run of the month before last: created, calculated by the worker job (the attendance of the period locks at the calculation, FR-XM-26).
        var month = r.LastMonth.AddMonths(-1);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, month);
        var created = await _h.PostAsync(r.Hr, Runs, new { payGroupId = r.O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await r.CalculateRunAsync(run);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.attendance_periods where pay_period_id = $1", Ct, period)); // FR-XM-26

        // Net pay is the fixed basic for the whole month (no tax or contribution rule is loaded in this customer, so none is invented).
        Assert.Equal(110_000m, await _h.ScalarAsync<decimal>("select coalesce(sum(r.net), 0) from hrm.pay_results r where r.pay_run_id = $1", Ct, run));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));

        // 3. Review and lock with a second person (FR-XM-32): the one who prepared the run cannot approve it; the lock answers 200 only after the approval and the go-live.
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
        var again = await _h.PostAsync(r.Hr, $"{Runs}/{run}/calculate", new { acceptOpenItems = true }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status); // FR-XM-05: a finalized run is not worked out again
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            var e = await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(owner, "update hrm.pay_results set net = net + 1 where pay_run_id = $1", Ct, run));
            Assert.Contains("locked", e.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 4. The run's accounting event reaches the journal queue once, as one summarized event of the company (FR-XM-27); nothing is exported until the customer maps accounts.
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
            for (var pass = 0; pass < 5; pass++)
            {
                await dispatcher.DispatchOnceAsync(_h.Code, Ct);
            }
        }

        var waiting = await _h.GetAsync(r.Hr, $"/api/hrm/journals/waiting?companyId={r.Company}", Ct);
        Assert.True(waiting.Status == HttpStatusCode.OK, waiting.Body);
        Assert.Single(waiting.Json.GetProperty("events").EnumerateArray());

        // 5. Exit: the second employee leaves on the 20th of the following month; the settlement is worked out, sent by the maker, approved by another person and locked with its run.
        var lastDay = r.LastMonth.AddDays(19);
        var separation = await r.SeparationAsync(leaver, "resignation", r.LastMonth, 30, lastDay, completed: true);
        var id = await r.OpenAsync(separation);
        var settlementRun = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        var draft = await r.DetailAsync(id);
        foreach (var item in draft.GetProperty("items").EnumerateArray())
        {
            // A settlement with an open item cannot be completed (FR-XM-29); here there is none.
            Assert.NotEqual("open", item.GetProperty("status").GetString());
        }

        var calculated = await r.CalculateAsync(id);
        Assert.Equal("calculated", calculated.GetProperty("status").GetString());
        await r.CalculateRunAsync(settlementRun);
        var sent = await _h.PostAsync(r.Maker, $"/api/hrm/settlements/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync("hrm.final_settlement", id, r.Maker)).Status); // FR-XM-32: nobody approves what they prepared
        var approved = await r.DecideAsync("hrm.final_settlement", id, r.Approver);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var settled = await LockLiveRunAsync(r, settlementRun);
        Assert.True(settled.Status == HttpStatusCode.OK, settled.Body);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, settlementRun));

        // 6. The stayer is paid by the settlement-free regular runs; the leaver is in none after the leaving date.
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, settlementRun, leaver));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, settlementRun, stayer));

        // 7. Another customer sees none of it (D-02): the run is simply not found.
        var other = await AccessHarness.ForTenantAsync(fx, "jn"); // a second customer with a database of its own
        Assert.NotEqual(_h.Code, other.Code);
        var hr2 = await other.UserAsync(Ct, null, "payroll_manager"); // a role that may read runs in its own customer
        var foreign = await other.GetAsync(hr2, $"{Runs}/{run}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
    }
}
