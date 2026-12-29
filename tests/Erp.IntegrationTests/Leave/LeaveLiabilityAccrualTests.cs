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

    /// <summary>One payable TEST type and its policy: up to <paramref name="cap"/> days paid out, at most <paramref name="carry"/> carried over a year end.</summary>
    private async Task<Guid> PayableTypeAsync(SettlementRig r, int cap, int? carry = null)
    {
        var type = await TypeAsync(r);
        var code = await _h.ScalarAsync<string>("select code from hrm.leave_types where id = $1", Ct, type);
        var from = r.Today.AddYears(-10);
        object rule = carry is { } days
            ? new { leaveType = code, entitlement = new { model = "manual" }, carryForward = new { cap = days, expiryMonths = 3 }, encashment = new { cap, rateBasis = "basic" } }
            : new { leaveType = code, entitlement = new { model = "manual" }, encashment = new { cap } };
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = new[] { rule } }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        return type;
    }

    private async Task EntryAsync(SettlementRig r, Guid employment, Guid type, string kind, decimal quantity, DateOnly date)
    {
        var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = type, kind, quantity, entryDate = SettlementRig.Iso(date), reason = "TEST entry" }, Ct);
        Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
    }

    /// <summary>S1.83b (R-2146, D2): a figure of zero that names no currency is written in the currency of the balance it closes, never in a placeholder.</summary>
    [Fact]
    public async Task FR_HRM_LVE_13_FR_HRM_CMP_07_S183b_a_liability_that_falls_to_zero_keeps_the_currency_of_the_pay_group_on_the_row_and_in_the_event()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        var type = await PayableTypeAsync(r, 10);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 60_000m);
        var before = r.LastMonth.AddMonths(-1);
        await EntryAsync(r, e, type, "opening", 13m, before);
        var currency = (await _h.ScalarAsync<string>("select currency_code from hrm.pay_groups where id = $1", Ct, r.O.PayGroup)).Trim();
        await r.AccrueAsync(await r.RegularMonthAsync(before));
        Assert.Equal($"20000:20000:{currency}", await r.LiabilityAsync(e, "leave_encashment")); // 10 payable days x 60,000 / 30 (TEST ONLY)

        // All 13 days are gone a month later: nothing is payable, so the figure has no wage and no currency of its own.
        await EntryAsync(r, e, type, "adjustment", -13m, r.LastMonth);
        var period = await r.RegularMonthAsync(r.LastMonth);
        await r.AccrueAsync(period);
        Assert.Equal($"20000:20000:{currency},-20000:0:{currency}", await r.LiabilityAsync(e, "leave_encashment"));
        Assert.Equal(currency, await _h.ScalarAsync<string>("select payload->>'currencyCode' from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and aggregate_id = $1", Ct, period));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.liability_accruals where company_id = $1 and trim(currency_code) = 'XXX'", Ct, r.Company));
    }

    /// <summary>S1.83b (R-2147, D3): the year end takes the carried days out on the last day and enters them on the next; they are owed on both.</summary>
    /// <remarks>With the month's payroll already locked, the payout is entered in the next month and is still owed on the last day too: 13 days, 26,000 (the figure put before the accountant in R-2147).</remarks>
    [Theory]
    [InlineData(false, 10_000)]
    [InlineData(true, 26_000)]
    public async Task FR_HRM_LVE_13_FR_HRM_LVE_11_S183b_on_the_last_day_of_a_leave_year_the_days_carried_over_are_still_owed_and_the_lapsed_and_paid_out_ones_are_not(bool monthLocked, int onTheLastDay)
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var type = await PayableTypeAsync(r, 8, 5);
        var year = r.Today.Year - 1;
        var last = new DateOnly(year, 12, 31);
        var (e, _) = await r.HireAsync(new DateOnly(year - 1, 1, 1), 60_000m);
        await EntryAsync(r, e, type, "opening", 15m, new DateOnly(year, 6, 1));
        var figures = async () => await InCustomerScopeAsync(async sp =>
        {
            var calculator = sp.GetServices<ILiabilityCalculator>().Single(c => c.Kind == "leave_encashment");
            return new[] { (await calculator.CalculateAsync(e, last.AddDays(-1), Ct)).Amount, (await calculator.CalculateAsync(e, last, Ct)).Amount, (await calculator.CalculateAsync(e, last.AddDays(1), Ct)).Amount };
        });
        Assert.Equal([16_000m, 16_000m, 16_000m], await figures()); // 8 of the 15 days are payable x 60,000 / 30 (TEST ONLY)

        if (monthLocked)
        {
            await r.RegularMonthAsync(new DateOnly(year, 12, 1));
        }

        // The year end, confirmed by a second person: 5 days carried over, 8 paid out, 2 lapsed.
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.QueueAsync("hrm.leave_year_end", new { leave_year = year }, company: r.Company, ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        var run = await _h.ScalarAsync<Guid>("select id from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, r.Company);
        var held = await _h.PostAsync(r.Hr, $"/api/hrm/leave-year-end-runs/{run}/confirm", new { reason = "TEST year closed" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("-8:5", await _h.ScalarAsync<string>("select concat_ws(':', sum(quantity) filter (where kind = 'encashment')::int, sum(quantity) filter (where kind = 'carry_forward' and quantity > 0)::int) from hrm.leave_ledger where employment_id = $1", Ct, e));

        // The day before: 16,000 as it was. The last day: the 5 days carried over, 10,000 (before S1.83b: nothing). The next day: the same 5 days, counted once.
        var after = await figures();
        Assert.Equal([16_000m, (decimal)onTheLastDay], after.Take(2).Select(a => a!.Value).ToList());
        Assert.Equal(10_000m, after[2]);
    }
}
