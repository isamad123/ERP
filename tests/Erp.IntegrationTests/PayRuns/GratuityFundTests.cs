using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.54 part c, gaps G6 and G7 (CR-126 S1.54c detail e to g; FR-HRM-PAY-26, FR-HRM-CMP-07) through the real API, the real policy resolver and PostgreSQL: the period
/// an employer fund covered (the person's statutory registration, recorded by HR) earns no gratuity once an admin's new policy version says so, by scheme code or by the
/// purpose of the company's scheme policy; the wage as the highest of the last final results once an admin's new version says so; the final settlement's calculator gives
/// the same figure.
/// <para><b>Every policy, table, scheme and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, tables <c>test.*</c>, schemes <c>test_*</c>); none stands for
/// any law (AS-4). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class GratuityFundTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] WageFlag = ["test_gratuity_wage"];
    private static readonly string[] ProvidentFund = ["provident_fund"];
    private static readonly string[] ReaderRights = [GratuityPermissions.Read, "hrm.employments.read", "hrm.policies.read", "hrm.compensation_assignments.read"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// TEST ONLY policy (fictional): entitled from 12 completed months, a part year of more than 6 months counts, one wage per counted year, no cap, rounded to 1; the wage
    /// and the fund exclusion as given.
    /// </summary>
    private static Dictionary<string, object?> Parameters(object wage, object? fund = null) => new()
    {
        ["entitlement"] = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Array.Empty<string>() },
        ["service"] = fund is null
            ? new { partYear = "threshold", thresholdMonths = 6, comparison = "more_than" }
            : new { partYear = "threshold", thresholdMonths = 6, comparison = "more_than", excludeFundPeriods = fund },
        ["wage"] = wage,
        ["amount"] = new { method = "formula", formula = "$wage" },
        ["cap"] = new { method = "none" },
        ["rounding"] = new { unit = 1, mode = "half_up" },
    };

    private static readonly object FromCompensation = new { source = "compensation", include = WageFlag };

    private async Task<JsonElement> FigureAsync(Guid user, Guid employment, DateOnly asOf)
    {
        var answer = await _h.GetAsync(user, $"/api/hrm/employments/{employment}/gratuity?asOf={Iso(asOf)}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    /// <summary>An admin-role HR user makes a new version of the policy and puts it in force from the date (the S1.23 policy API).</summary>
    private async Task NewVersionAsync(PayRunRig rig, Guid policy, object parameters, DateOnly from)
    {
        var draft = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var activated = await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(from), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
    }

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

    [Fact]
    public async Task FR_HRM_PAY_26_FR_HRM_CMP_07_G7_an_admins_new_version_leaves_out_the_period_an_employer_fund_covered_by_scheme_or_by_purpose()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var from = rig.Today.AddYears(-8);
        var basic = await rig.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_gratuity_wage = true } });
        var pfEe = await rig.ComponentAsync("deduction", 5, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, contribution = true } });
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "gratuity", Parameters(FromCompensation), from, Ct, "test_gratuity_" + tag);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "gratuity", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ReaderRights, [("*", "all")], [("*", "class:salary", "read_only")]), null, rig.Today.AddDays(-1), null, Ct);

        var joined = rig.Today.AddYears(-5);
        var employment = await rig.HireAsync(joined);
        await rig.PayAsync(employment, structure, joined, (basic.Id, 60_000m));

        // HR records the person's membership of a TEST provident fund from the start of year 4 (a statutory registration, effective dated).
        var scheme = "test_pf_" + tag;
        var registered = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/statutory-registrations", new { scheme, isApplicable = true, validFrom = Iso(joined.AddYears(3)) }, Ct);
        Assert.True(registered.Status == HttpStatusCode.Created, registered.Body);

        // By hand (TEST ONLY): the day before today is 5 whole years of service: 5 x 60,000 = 300,000 while the policy excludes no fund period.
        var asOf = rig.Today.AddDays(-1);
        var before = await FigureAsync(reader, employment, asOf);
        Assert.Equal((300_000m, 5m), (before.GetProperty("amount").GetDecimal(), before.GetProperty("countedYears").GetDecimal()));

        // An admin-role HR user excludes the periods of that scheme by a new policy version: the next calculation counts only the 3 uncovered years: 180,000. The whole
        // service is still shown, the trace names the covered span, and the settlement's calculator gives the same figure.
        await NewVersionAsync(rig, policy, Parameters(FromCompensation, new { schemes = new[] { scheme } }), asOf.AddDays(-30));
        var after = await FigureAsync(reader, employment, asOf);
        Assert.Equal((180_000m, 3m, 5), (after.GetProperty("amount").GetDecimal(), after.GetProperty("countedYears").GetDecimal(), after.GetProperty("serviceYears").GetInt32()));
        Assert.Contains(after.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains($"{scheme} {Iso(joined.AddYears(3))} to {Iso(asOf)}", StringComparison.Ordinal));
        var line = await InCustomerScopeAsync(sp => sp.GetServices<ISettlementCalculator>().Single(c => c.Code == "gratuity").CalculateAsync(new SettlementCalculationRequest(employment, asOf), Ct));
        Assert.Equal(("calculated", (decimal?)180_000m), (line!.Status, line.Amount));

        // By purpose: the company's contribution scheme policy of that code is a provident fund (TEST scheme), so a version naming the purpose gives the same answer.
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, rig.Company, from, "rate", 0.1m);
        await _h.ActivePolicyAsync(rig.Hr, rig.Company, "contribution_scheme", new
        {
            purpose = "provident_fund", provincial = false,
            @base = new { method = "components", include = WageFlag },
            ceiling = new { method = "none" },
            employee = new { method = "rate", rateTable = rate, component = pfEe.Code },
            employer = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
            registrationNumberRequired = false,
        }, from, Ct, scheme);
        await NewVersionAsync(rig, policy, Parameters(FromCompensation, new { purposes = ProvidentFund }), asOf.AddDays(-20));
        Assert.Equal(180_000m, (await FigureAsync(reader, employment, asOf)).GetProperty("amount").GetDecimal());

        // The registration ended (the person left the fund in year 5): the uncovered service is years 1 to 3 and the last year: 4 counted years, 240,000.
        var id = registered.Json.GetProperty("id").GetGuid();
        var ended = await _h.PutAsync(rig.Hr, $"/api/hrm/statutory-registrations/{id}", new { effectiveFrom = Iso(joined.AddYears(4)), isApplicable = false, exemptionReason = "TEST left the fund", rowVersion = registered.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(ended.Status is HttpStatusCode.OK or HttpStatusCode.Created, ended.Body); // a change from a date ends the row and starts a new one
        Assert.Equal((240_000m, 4m), ((await FigureAsync(reader, employment, asOf)).GetProperty("amount").GetDecimal(), (await FigureAsync(reader, employment, asOf)).GetProperty("countedYears").GetDecimal()));

        // A version that names no scheme and no purpose is refused when the admin saves it.
        var refused = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters = Parameters(FromCompensation, new { }) }, Ct);
        Assert.True(refused.Body.Contains("errors.hrm.pay.gratuity.policy.fund_periods", StringComparison.Ordinal), refused.Body);
    }

    [Fact]
    public async Task FR_HRM_PAY_26_G6_an_admins_new_version_takes_the_highest_of_the_last_final_results_as_the_wage()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var from = rig.Period.Start.AddYears(-4);
        var basic = await rig.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_gratuity_wage = true } });
        var piece = await rig.ComponentAsync("earning", 2, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { test_gratuity_wage = true } }, oneTime: true);
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var startYear = rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1;
        var generated = await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = startYear - 1 }, Ct); // the period before may be of the tax year before
        Assert.True(generated.Status == HttpStatusCode.Created, generated.Body);
        var average = new { source = "results", include = WageFlag, periods = 12, shortHistory = "average_available" };
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "gratuity", Parameters(average), from, Ct, "test_gratuity_" + tag);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "gratuity", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ReaderRights, [("*", "all")], [("*", "class:salary", "read_only")]), null, rig.Today.AddDays(-1), null, Ct);

        var joined = rig.Period.Start.AddYears(-3);
        var employment = await rig.HireAsync(joined);
        await rig.PayAsync(employment, structure, joined, (basic.Id, 40_000m));

        // Two final regular results: the period before the rig's (with a TEST piece-rate payment of 30,000) and the rig's own; locked by SQL as the S1.38 tests do.
        var earlier = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and end_date < $2 order by end_date desc limit 1", Ct, rig.Group, rig.Period.Start);
        var input = await _h.PostAsync(rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = employment, payPeriodId = earlier, componentId = piece.Id, amount = 30_000m, sourceType = "bonus" } } }, Ct);
        Assert.True(input.Status is HttpStatusCode.Created or HttpStatusCode.OK, input.Body);
        foreach (var period in new[] { earlier, rig.Period.Id })
        {
            var run = await rig.RunAsync(period);
            await rig.AskAsync(run);
            await rig.RunJobsAsync();
            await _h.ExecAsync("update hrm.pay_runs set status = 'locked', row_version = row_version + 1 where id = $1", Ct, run);
            await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1", Ct, run);
        }

        var wages = await _h.ScalarAsync<decimal>("""
            select max(w) from (select x.pay_period_id, sum(l.amount) w from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id
                                where x.employment_id = $1 and l.component_id in ($2, $3) group by x.pay_period_id) s
            """, Ct, employment, basic.Id, piece.Id);
        var total = await _h.ScalarAsync<decimal>("""
            select sum(l.amount) from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id where x.employment_id = $1 and l.component_id in ($2, $3)
            """, Ct, employment, basic.Id, piece.Id);
        var asOf = rig.Period.End;
        var avg = await FigureAsync(reader, employment, asOf);
        Assert.Equal(decimal.Round(total / 2, 4), avg.GetProperty("wage").GetDecimal());

        // An admin-role HR user changes the wage to the highest of the last 12 final results by a new version: the next calculation takes the higher month (the one with
        // the piece-rate payment), 3 counted years.
        await NewVersionAsync(rig, policy, Parameters(new { source = "highest_of_last_n", include = WageFlag, periods = 12, shortHistory = "average_available" }), asOf.AddDays(-5));
        var highest = await FigureAsync(reader, employment, asOf);
        Assert.Equal((wages, 3m, wages * 3), (highest.GetProperty("wage").GetDecimal(), highest.GetProperty("countedYears").GetDecimal(), highest.GetProperty("amount").GetDecimal()));
        Assert.True(wages > total / 2);
        Assert.Contains(highest.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains("the highest of the last 2 final results (of 12: the highest of those found)", StringComparison.Ordinal));
        // Review S1.54c finding 1: a reversed result paid nothing, so it is never the wage. Reverse the higher month (recorded as the S1.39b reversal records it):
        // the wage is now the other month's, 1 period found.
        var higher = await _h.ScalarAsync<Guid>("""
            select x.id from hrm.pay_results x join hrm.pay_result_lines l on l.result_id = x.id
            where x.employment_id = $1 and l.component_id in ($2, $3) group by x.id order by sum(l.amount) desc limit 1
            """, Ct, employment, basic.Id, piece.Id);
        await _h.ExecAsync("insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by) values ($1, $2, $3, 'TEST wrong piece count', $4, now(), now(), $4)",
            Ct, Guid.CreateVersion7(), rig.Company, higher, rig.Manager);
        var lower = total - wages;
        var reversed = await FigureAsync(reader, employment, asOf);
        Assert.Equal((lower, lower * 3), (reversed.GetProperty("wage").GetDecimal(), reversed.GetProperty("amount").GetDecimal()));
        Assert.Contains(reversed.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains("the highest of the last 1 final results", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR_HRM_PAY_26_G7_review_finding_3_the_fund_years_of_an_earlier_company_of_the_same_service_earn_no_gratuity()
    {
        // Company A: the person joined 8 years ago and was in A's TEST provident fund throughout; then moved to company B keeping the service start (a transfer:
        // B's employment names A's as the previous one and carries its service start, S1.20c). B's policy leaves out provident-fund periods by purpose; the purpose is
        // that of A's scheme policy, in A.
        var a = await PayRunRig.CreateAsync(_h, fx);
        var b = await PayRunRig.CreateAsync(_h, fx);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var from = a.Today.AddYears(-10);
        var scheme = "test_pf_" + tag;
        var joined = a.Today.AddYears(-8);
        var moved = a.Today.AddYears(-2);
        var first = await a.HireAsync(joined);
        var registered = await _h.PostAsync(a.Hr, $"/api/hrm/employments/{first}/statutory-registrations", new { scheme, isApplicable = true, validFrom = Iso(joined) }, Ct);
        Assert.True(registered.Status == HttpStatusCode.Created, registered.Body);
        var pfEe = await a.ComponentAsync("deduction", 5, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, contribution = true } });
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, a.Company, from, "rate", 0.1m);
        await _h.ActivePolicyAsync(a.Hr, a.Company, "contribution_scheme", new
        {
            purpose = "provident_fund", provincial = false,
            @base = new { method = "components", include = WageFlag },
            ceiling = new { method = "none" },
            employee = new { method = "rate", rateTable = rate, component = pfEe.Code },
            employer = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
            registrationNumberRequired = false,
        }, from, Ct, scheme);

        var basic = await b.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_gratuity_wage = true } });
        var structure = await b.StructureAsync(from, (basic.Id, 1, null, null));
        var (policy, _) = await _h.ActivePolicyAsync(b.Hr, b.Company, "gratuity", Parameters(FromCompensation, new { purposes = ProvidentFund }), from, Ct, "test_gratuity_" + tag);
        var set = await _h.ActivateSetAsync(b.Hr, b.Company, "gratuity", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ReaderRights, [("*", "all")], [("*", "class:salary", "read_only")]), null, b.Today.AddDays(-1), null, Ct);
        var second = await b.HireAsync(moved);
        await b.PayAsync(second, structure, moved, (basic.Id, 60_000m));
        await _h.ExecAsync("update hrm.employments set previous_employment_id = $2, service_start_date = $3, row_version = row_version + 1 where id = $1", Ct, second, first, joined);

        // By hand (TEST ONLY): 8 years of service from the first company's start, the 6 in A's fund left out (A's registration still runs, but only service days
        // count: the fund covers from joining to the asked day, so the gratuity of B's 2 years would also be covered: all covered). End A's registration at the move
        // so the fund covers exactly the first 6 years: 2 counted years, 120,000 (not 8 x 60,000).
        var ended = await _h.PutAsync(a.Hr, $"/api/hrm/statutory-registrations/{registered.Json.GetProperty("id").GetGuid()}", new { effectiveFrom = Iso(moved), isApplicable = false, exemptionReason = "TEST moved to company B", rowVersion = registered.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(ended.Status is HttpStatusCode.OK or HttpStatusCode.Created, ended.Body);
        var asOf = b.Today.AddDays(-1);
        var figure = await FigureAsync(reader, second, asOf);
        Assert.Equal((8, 2m, 120_000m), (figure.GetProperty("serviceYears").GetInt32(), figure.GetProperty("countedYears").GetDecimal(), figure.GetProperty("amount").GetDecimal()));
        Assert.Contains(figure.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains($"{scheme} {Iso(joined)} to {Iso(moved.AddDays(-1))}", StringComparison.Ordinal));
    }

}
