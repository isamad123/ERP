#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Compensation;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Leave;

/// <summary>
/// FR-HRM-LVE-13 (S1.73b, R-1270): the leave liability of a person on a date, as the <c>leave_encashment</c> kind of the S1.44b accrual: days from the ledger up to the date, the payable part from the
/// leave policy and the value from the settlement's own leave formula. <b>Every policy, formula and number here is FICTIONAL and for tests only</b> (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LeaveLiabilityAccrualTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }

    private async Task<Guid> TypeAsync(SettlementRig r)
    {
        var made = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code = SettlementRig.Code("TL"), nameI18n = new { en = "TEST leave", ur = "ٹیسٹ چھٹی" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> HireWithBalanceAsync(SettlementRig r, Guid type, decimal balance)
    {
        var (e, _) = await r.HireAsync(r.Today.AddYears(-3), 60_000m);
        var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/leave-ledger", new { leaveTypeId = type, kind = "opening", quantity = balance, entryDate = SettlementRig.Iso(r.Today), reason = "TEST taken over" }, Ct);
        Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
        return e;
    }

    [Fact]
    public async Task FR_HRM_LVE_13_the_leave_liability_of_a_person_is_the_days_of_the_ledger_on_the_date_valued_by_the_settlement_formula_a_missing_rule_is_reported_never_zero()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var payable = await TypeAsync(r);
        var lapses = await TypeAsync(r);
        var unnamed = await TypeAsync(r);
        var from = r.Today.AddYears(-10);
        var types = new List<object>();
        foreach (var (type, encashment) in new (Guid, object?)[] { (payable, new { cap = 10 }), (lapses, null) })
        {
            var code = await _h.ScalarAsync<string>("select code from hrm.leave_types where id = $1", Ct, type);
            types.Add(encashment is null ? new { leaveType = code, entitlement = new { model = "manual" } } : (object)new { leaveType = code, entitlement = new { model = "manual" }, encashment });
        }

        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        var valued = await HireWithBalanceAsync(r, payable, 13m);   // 10 payable x 60,000 / 30 = 20,000 (TEST ONLY)
        var notPayable = await HireWithBalanceAsync(r, lapses, 5m);
        var noPolicy = await HireWithBalanceAsync(r, unnamed, 4m);

        var figures = await InCustomerScopeAsync(async sp =>
        {
            var calculator = sp.GetServices<ILiabilityCalculator>().Single(c => c.Kind == "leave_encashment");
            return new[]
            {
                await calculator.CalculateAsync(valued, r.Today, Ct),
                await calculator.CalculateAsync(notPayable, r.Today, Ct),
                await calculator.CalculateAsync(noPolicy, r.Today, Ct),
                await calculator.CalculateAsync(valued, r.Today.AddDays(-1), Ct), // the day before the opening entry: no balance yet
            };
        });

        Assert.Equal(("calculated", 20_000m), (figures[0].Status, figures[0].Amount));
        Assert.Contains("balance 13 payable 10 day", figures[0].Basis, StringComparison.Ordinal); // the days are on the row (LVE-13: days and value)
        Assert.Equal(("not_entitled", 0m), (figures[1].Status, figures[1].Amount));
        Assert.Equal("rule_missing", figures[2].Status);
        Assert.Null(figures[2].Amount); // never zero for a missing rule
        Assert.Equal("errors.hrm.leave.value.no_leave_policy", figures[2].ReasonKey);
        Assert.Equal(("not_entitled", 0m, "no balance"), (figures[3].Status, figures[3].Amount, figures[3].Basis)); // ledger balance as of the date

        // S1.75b (review M4, R-2183): a salary agreed in another currency than the pay group pays in is no known wage; the days are reported, never valued.
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select code from ref.currencies where code <> pay_groups.currency_code order by code limit 1) where company_id = $1", Ct, r.Company);
        var foreign = await InCustomerScopeAsync(sp => sp.GetServices<ILiabilityCalculator>().Single(c => c.Kind == "leave_encashment").CalculateAsync(valued, r.Today, Ct));
        Assert.Equal(("rule_missing", (decimal?)null, "errors.hrm.pay.fx.wage_other_currency"), (foreign.Status, foreign.Amount, foreign.ReasonKey));
    }
}
