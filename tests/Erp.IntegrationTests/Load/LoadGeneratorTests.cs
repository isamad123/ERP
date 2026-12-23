using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// The load harness stays re-runnable and deterministic (slice S1.52 acceptance: same seed, same data hash). The normal suite builds a small synthetic customer
/// twice with the same seed, in two customers of their own, and compares the data hashes and the counts; the load scenarios themselves run only in the manual
/// workflow (<c>Suite=Load</c>). The Release 1.1 part (S1.76c) is built and compared the same way.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LoadGeneratorTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S152_GHR_01_the_same_seed_gives_the_same_synthetic_customer_and_the_same_data_hash()
    {
        var options = new LoadOptions(36, "det152", 3);
        var first = await AccessHarness.ForTenantAsync(fx, "lga");
        var second = await AccessHarness.ForTenantAsync(fx, "lgb");
        first.Clock.Reset(); // the same day for both: the data is built around the payroll month of the run's date
        second.Clock.Reset();
        var a = await LoadGenerator.BuildAsync(first, fx, options);
        var b = await LoadGenerator.BuildAsync(second, fx, options);
        Assert.Matches("^[0-9a-f]{32}$", a.DataHash);
        Assert.Equal(a.DataHash, b.DataHash);

        // What Release 1.1 adds (S1.76c): phones, sessions, accepted notices, push tokens and tasks, by the same rule: the same seed, the same hash.
        var phones = await Release11World.BuildAsync(first, fx, a);
        Assert.Matches("^[0-9a-f]{32}$", phones.DataHash);
        Assert.Equal(phones.DataHash, (await Release11World.BuildAsync(second, fx, b)).DataHash);

        // The shape: every copy employed, rostered, punched, with day results and payroll results at rest for each history month, one in five with a loan.
        foreach (var (h, w) in new[] { (first, a), (second, b) })
        {
            Assert.Equal(33L, await h.ScalarAsync<long>("select count(*) from hrm.employments where company_id = $1 and employee_no like 'L%'", Ct, w.Company));
            Assert.Equal(36L, await h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1", Ct, w.HistoryRun));
            Assert.Equal(36L * 2, await h.ScalarAsync<long>("select count(*) from hrm.pay_results r join hrm.pay_runs u on u.id = r.pay_run_id where u.pay_group_id = $1", Ct, w.Pay.Group));
            Assert.Equal(6L, await h.ScalarAsync<long>("select count(*) from hrm.loans l join hrm.employments e on e.id = l.employment_id where e.employee_no like 'L%' and e.company_id = $1", Ct, w.Company));
            Assert.True(await h.ScalarAsync<long>("select count(*) from hrm.attendance_events where idempotency_key like 'load:%'", Ct) > 0);
            Assert.True(await h.ScalarAsync<long>("select count(distinct employment_id) from hrm.attendance_days where work_date < $1", Ct, w.Anchor) == 33);
        }
    }
}
