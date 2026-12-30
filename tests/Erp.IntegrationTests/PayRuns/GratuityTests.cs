using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// The gratuity mechanism of slice S1.37b through the real API, the real policy resolver and a real PostgreSQL (FR-HRM-PAY-26, FR-HRM-CMP-04, -07, GHR-06, FR-XM-29):
/// a test policy gives a hand-worked amount at three dates; below the minimum service it is zero with the reason; the final settlement's calculator (S1.43) gives the
/// same figure and refuses completion without a rule; the wage from the average of final results through a draft version (the impact preview); field security and the
/// access log on the figure HR sees.
/// <para><b>Every policy, table and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, tables <c>test.*</c>); none stands for any law, gratuity formula,
/// minimum service or entitlement (AS-4, R-002, R-239). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class GratuityTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] WageFlag = ["test_gratuity_wage"];
    private static readonly string[] Absconding = ["absconding"];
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

    private sealed record Rig(PayRunRig Pay, string Tag, Guid Basic, Guid House, Guid Structure, Guid Reader, Guid Blind);

    private async Task<Rig> RigAsync()
    {
        var pay = await PayRunRig.CreateAsync(_h, fx);
        var from = pay.Today.AddYears(-8);
        var basic = await pay.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_gratuity_wage = true } });
        var house = await pay.ComponentAsync("earning", 2, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { taxable = true } });
        var structure = await pay.StructureAsync(from, (basic.Id, 1, null, null), (house.Id, 2, null, null));
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ReaderRights, [("*", "all")], [("*", "class:salary", "read_only")]), null, pay.Today.AddDays(-1), null, Ct);
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, ReaderRights, [("*", "all")]), null, pay.Today.AddDays(-1), null, Ct);
        return new Rig(pay, Guid.NewGuid().ToString("N")[..6], basic.Id, house.Id, structure, reader, blind);
    }

    /// <summary>A TEST ONLY table version of the company in force from the date (rows: lower bound, upper bound, fixed amount, rate).</summary>
    private async Task TableAsync(Guid company, string code, string kind, DateOnly from, params (decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $4, '{"en": "TEST ONLY fictional gratuity table"}'::jsonb, $5, now(), $1, now(), $1)
            """, Ct, id, code, company, kind, from);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Lower, row.Upper, row.Fixed, row.Rate);
        }

        await tx.CommitAsync(Ct);
    }

    /// <summary>
    /// TEST ONLY policy (fictional): entitled from 12 completed months, absconding earns nothing, a part year of more than 6 months counts as a year, the wage is the
    /// compensation of components flagged test_gratuity_wage, one wage per counted year, capped by a table at 500,000, rounded to 1. Assigned to permanent employees.
    /// </summary>
    private static object Parameters(Rig r, object? wage = null) => new
    {
        entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Absconding },
        service = new { partYear = "threshold", thresholdMonths = 6, comparison = "more_than" },
        wage = wage ?? new { source = "compensation", include = WageFlag },
        amount = new { method = "formula", formula = "$wage" },
        cap = new { method = "table", table = $"test.gratuity_cap_{r.Tag}" },
        rounding = new { unit = 1, mode = "half_up" },
    };

    private async Task<Guid> PolicyAsync(Rig r)
    {
        var from = r.Pay.Today.AddYears(-8);
        await TableAsync(r.Pay.Company, $"test.gratuity_cap_{r.Tag}", "ceiling", from, (null, null, 500_000m, null));
        var (policy, _) = await _h.ActivePolicyAsync(r.Pay.Hr, r.Pay.Company, "gratuity", Parameters(r), from, Ct, "test_gratuity_" + r.Tag);
        var set = await _h.ActivateSetAsync(r.Pay.Hr, r.Pay.Company, "gratuity", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return policy;
    }

    private async Task<JsonElement> FigureAsync(Guid user, Guid employment, DateOnly asOf, Guid? version = null)
    {
        var answer = await _h.GetAsync(user, $"/api/hrm/employments/{employment}/gratuity?asOf={Iso(asOf)}{(version is { } v ? "&policyVersionId=" + v : "")}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    /// <summary>Runs code in a service scope bound to the harness's customer (the in-process contracts S1.43 and S1.44b call).</summary>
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
    public async Task FR_HRM_PAY_26_FR_HRM_CMP_07_a_test_policy_gives_the_hand_worked_gratuity_at_three_dates_and_the_settlement_the_same_figure()
    {
        var r = await RigAsync();
        await PolicyAsync(r);
        var joined = new DateOnly(r.Pay.Today.Year - 1, r.Pay.Today.Month, 15);
        var e = await r.Pay.HireAsync(joined);
        await r.Pay.PayAsync(e, r.Structure, joined, (r.Basic, 60_000m), (r.House, 20_000m));

        // By hand (TEST ONLY): wage 60,000 (BASIC flagged; HOUSE not), one wage per counted year.
        //   joined + 11 months - 1 day: 10 months and some days, below 12 months -> not entitled, 0
        //   joined + 54 months - 1 day: 4 years 6 months 0 days -> 4 counted years -> 240,000
        //   joined + 54 months:         4 years 6 months 1 day  -> 5 counted years -> 300,000
        var below = await FigureAsync(r.Reader, e, joined.AddMonths(11).AddDays(-1));
        Assert.Equal(("not_entitled", 0m, "errors.hrm.pay.gratuity.below_minimum_service"), (below.GetProperty("status").GetString(), below.GetProperty("amount").GetDecimal(), below.GetProperty("reasonKey").GetString()));
        var four = await FigureAsync(r.Reader, e, joined.AddMonths(54).AddDays(-1));
        Assert.Equal(("calculated", 240_000m, 4m, 60_000m), (four.GetProperty("status").GetString(), four.GetProperty("amount").GetDecimal(), four.GetProperty("countedYears").GetDecimal(), four.GetProperty("wage").GetDecimal()));
        Assert.Equal((4, 6, 0), (four.GetProperty("serviceYears").GetInt32(), four.GetProperty("serviceMonths").GetInt32(), four.GetProperty("serviceDays").GetInt32()));
        var five = await FigureAsync(r.Reader, e, joined.AddMonths(54));
        Assert.Equal((300_000m, 5m), (five.GetProperty("amount").GetDecimal(), five.GetProperty("countedYears").GetDecimal()));
        Assert.Contains(five.GetProperty("steps").EnumerateArray(), s => s.GetString()!.StartsWith("policy test_gratuity_" + r.Tag, StringComparison.Ordinal));
        Assert.Contains(five.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains($"test.gratuity_cap_{r.Tag} (version ", StringComparison.Ordinal));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.employments' and entity_id = $1 and actor_user_id = $2 and 'gratuity.amount' = any(fields)", Ct, e, r.Reader));

        // GHR-06: without the salary class the status and service are shown, never the amount, the wage or the steps; nothing is logged for that person.
        var blind = await FigureAsync(r.Blind, e, joined.AddMonths(54));
        Assert.Equal(("calculated", false, 5m), (blind.GetProperty("status").GetString(), blind.GetProperty("amountsShown").GetBoolean(), blind.GetProperty("countedYears").GetDecimal()));
        Assert.False(blind.TryGetProperty("amount", out _));
        Assert.False(blind.TryGetProperty("steps", out _));
        Assert.DoesNotContain("300000", blind.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.employments' and actor_user_id = $1", Ct, r.Blind));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.Pay.Hr, $"/api/hrm/employments/{e}/gratuity", Ct)).Status); // HR administrators have no gratuity right by default

        // GHR-06 (review S1.37b finding 3): the salary class counts on the employee's own compensation row under the caller's scope of that table: a reader whose
        // compensation right covers only their own record sees no amount of this employee, though the salary class is granted.
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ReaderRights, [("hrm.employments", "all"), ("hrm.compensation_assignments", "own")], [("*", "class:salary", "read_only")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        var scoped = await FigureAsync(narrow, e, joined.AddMonths(54));
        Assert.Equal(("calculated", false), (scoped.GetProperty("status").GetString(), scoped.GetProperty("amountsShown").GetBoolean()));
        Assert.False(scoped.TryGetProperty("amount", out _));

        // The final settlement (S1.43 contract): the same figure for the last working day, and a leaving kind the policy excludes earns nothing.
        var lastDay = joined.AddMonths(54);
        var line = await InCustomerScopeAsync(sp => sp.GetServices<ISettlementCalculator>().Single(c => c.Code == "gratuity").CalculateAsync(new SettlementCalculationRequest(e, lastDay), Ct));
        Assert.Equal(("gratuity", "calculated", (decimal?)300_000m, true), (line!.Kind, line.Status, line.Amount, line.AllowsCompletion));
        var absconded = await InCustomerScopeAsync(sp => sp.GetServices<ISettlementCalculator>().Single(c => c.Code == "gratuity").CalculateAsync(new SettlementCalculationRequest(e, lastDay, "absconding"), Ct));
        Assert.Equal(("not_applicable", (decimal?)0m, "errors.hrm.pay.gratuity.separation_kind_excluded"), (absconded!.Status, absconded.Amount, absconded.ReasonKey));

        // A recorded exit ends the service on the last working day, whatever later date is asked.
        await r.Pay.SettingAsync("hrm.sep.recorded_exit_needs_approval", false);
        var exitDay = joined.AddMonths(19).AddDays(-1); // 1 year 7 months 0 days: more than 6 months of a part year, 2 counted years
        var exit = await _h.PostAsync(r.Pay.Hr, "/api/hrm/separations", new { employmentId = e, kind = "termination", lastWorkingDay = Iso(exitDay), note = "TEST leaver" }, Ct);
        Assert.True(exit.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, exit.Body);
        var after = await FigureAsync(r.Reader, e, joined.AddMonths(54));
        Assert.Equal((Iso(exitDay), "termination", 2m), (after.GetProperty("serviceEnd").GetString(), after.GetProperty("separationKind").GetString(), after.GetProperty("countedYears").GetDecimal()));
        Assert.Equal(120_000m, after.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task FR_HRM_PAY_26_FR_XM_29_without_a_gratuity_policy_the_figure_is_rule_missing_never_zero_and_the_settlement_cannot_complete()
    {
        var r = await RigAsync(); // a company of its own: no gratuity policy
        var joined = r.Pay.Today.AddYears(-6);
        var e = await r.Pay.HireAsync(joined);
        await r.Pay.PayAsync(e, r.Structure, joined, (r.Basic, 60_000m));
        var figure = await FigureAsync(r.Reader, e, r.Pay.Today);
        Assert.Equal(("rule_missing", "errors.hrm.pay.gratuity.no_rule", true), (figure.GetProperty("status").GetString(), figure.GetProperty("reasonKey").GetString(), figure.GetProperty("amountsShown").GetBoolean()));
        Assert.False(figure.TryGetProperty("amount", out var none) && none.ValueKind != JsonValueKind.Null); // never a zero
        var line = await InCustomerScopeAsync(sp => sp.GetServices<ISettlementCalculator>().Single(c => c.Code == "gratuity").CalculateAsync(new SettlementCalculationRequest(e, r.Pay.Today), Ct));
        Assert.Equal(("rule_missing", (decimal?)null, false), (line!.Status, line.Amount, line.AllowsCompletion));
        var accrual = await InCustomerScopeAsync(sp => sp.GetRequiredService<IGratuityCalculator>().AmountAsync(new GratuityRequest(e, r.Pay.Today), Ct));
        Assert.Equal((GratuityAmount.RuleMissing, false), (accrual!.Status, accrual.IsFigure));
        Assert.Null(await InCustomerScopeAsync(sp => sp.GetRequiredService<IGratuityCalculator>().AmountAsync(new GratuityRequest(Guid.CreateVersion7(), r.Pay.Today), Ct)));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Reader, $"/api/hrm/employments/{Guid.CreateVersion7()}/gratuity", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_26_GHR_08_a_draft_version_previews_the_wage_from_the_average_of_final_results_without_changing_the_policy_in_force()
    {
        var r = await RigAsync();
        var policy = await PolicyAsync(r);
        var joined = r.Pay.Period.Start.AddYears(-3);
        var e = await r.Pay.HireAsync(joined);
        await r.Pay.PayAsync(e, r.Structure, joined, (r.Basic, 60_000m), (r.House, 20_000m));

        // One final regular result (the rig's period, locked by SQL as the S1.38 tests do).
        var run = await r.Pay.RunAsync();
        await r.Pay.AskAsync(run);
        await r.Pay.RunJobsAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', row_version = row_version + 1 where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1", Ct, run);
        var basicPaid = await _h.ScalarAsync<decimal>("select l.amount from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id where x.pay_run_id = $1 and l.component_id = $2", Ct, run, r.Basic);

        // A draft version averaging the last 3 final results (only 1 exists): with "incomplete" the preview says so; the policy in force is untouched.
        var draft = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters = Parameters(r, new { source = "results", include = WageFlag, periods = 3, shortHistory = "incomplete" }) }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var version = draft.Json.GetProperty("id").GetGuid();
        var asOf = r.Pay.Period.End;
        var preview = await FigureAsync(r.Reader, e, asOf, version);
        Assert.Equal(("incomplete", "errors.hrm.pay.gratuity.wage_history_short", true), (preview.GetProperty("status").GetString(), preview.GetProperty("reasonKey").GetString(), preview.GetProperty("preview").GetBoolean()));
        var inForce = await FigureAsync(r.Reader, e, asOf);
        Assert.Equal(("calculated", 60_000m, false), (inForce.GetProperty("status").GetString(), inForce.GetProperty("wage").GetDecimal(), inForce.GetProperty("preview").GetBoolean()));

        // With "average_available" the wage is the one final result's flagged BASIC line (HOUSE is not flagged); 3 counted years.
        var other = await _h.PutAsync(r.Pay.Hr, $"/api/hrm/policy-versions/{version}/parameters", new
        {
            parameters = Parameters(r, new { source = "results", include = WageFlag, periods = 3, shortHistory = "average_available" }), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64(),
        }, Ct);
        Assert.True(other.Status == HttpStatusCode.OK, other.Body);
        var averaged = await FigureAsync(r.Reader, e, asOf, version);
        Assert.Equal(("calculated", basicPaid, 3m, basicPaid * 3), (averaged.GetProperty("status").GetString(), averaged.GetProperty("wage").GetDecimal(), averaged.GetProperty("countedYears").GetDecimal(), averaged.GetProperty("amount").GetDecimal()));
        Assert.Contains(averaged.GetProperty("steps").EnumerateArray(), s => s.GetString()!.Contains("wage from the last 1 final results (of 3", StringComparison.Ordinal));

        // A version of another type, or unknown, is refused; a reader without policy read may not name one.
        var unknown = await _h.GetAsync(r.Reader, $"/api/hrm/employments/{e}/gratuity?policyVersionId={Guid.CreateVersion7()}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Equal("errors.hrm.pay.gratuity.version_unknown", unknown.Json.GetProperty("errors").GetProperty("policyVersionId")[0].GetString());
        var noPolicyRead = await _h.UserAsync(Ct);
        await _h.AssignAsync(noPolicyRead, await _h.RoleAsync(Ct, [GratuityPermissions.Read, "hrm.employments.read", "hrm.compensation_assignments.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(noPolicyRead, $"/api/hrm/employments/{e}/gratuity?policyVersionId={version}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(noPolicyRead, $"/api/hrm/employments/{e}/gratuity", Ct)).Status);
    }

    [Fact]
    public async Task S175b_review_M4_FR_HRM_PAY_26_37_a_salary_agreed_in_another_currency_than_the_pay_group_pays_is_no_known_wage()
    {
        var r = await RigAsync();
        await PolicyAsync(r);
        var joined = r.Pay.Today.AddYears(-3);
        var e = await r.Pay.HireAsync(joined);
        await r.Pay.PayAsync(e, r.Structure, joined, (r.Basic, 60_000m), (r.House, 20_000m));
        Assert.Equal("calculated", (await FigureAsync(r.Reader, e, r.Pay.Today)).GetProperty("status").GetString());

        // The pay group pays in another currency than the salary is agreed in: incomplete with the reason, no amount.
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select code from ref.currencies where code <> pay_groups.currency_code order by code limit 1) where id = $1", Ct, r.Pay.Group);
        var figure = await FigureAsync(r.Reader, e, r.Pay.Today);
        Assert.Equal(("incomplete", "errors.hrm.pay.fx.wage_other_currency"), (figure.GetProperty("status").GetString(), figure.GetProperty("reasonKey").GetString()));
        Assert.True(!figure.TryGetProperty("amount", out var amount) || amount.ValueKind == JsonValueKind.Null, figure.GetRawText());
    }

    /// <summary>R-3820: a reason for leaving nobody can record would exclude nobody, and the gratuity would be paid without a word.</summary>
    [Fact]
    public async Task G7_R_3820_FR_HRM_PAY_26_a_gratuity_rule_names_only_reasons_for_leaving_the_customer_has()
    {
        var r = await RigAsync();
        async Task<Answer> CreateAsync(params string[] reasons) => await _h.PostAsync(r.Pay.Hr, PolicyTestSupport.Policies, new
        {
            companyId = r.Pay.Company, policyType = "gratuity", code = "test_reasons_" + Guid.NewGuid().ToString("N")[..6], name = new { en = "TEST reasons", ur = "ٹیسٹ" }, parameters = With(Parameters(r), reasons),
        }, Ct);

        var wrong = await CreateAsync("misconduct", "misconduct_typed_wrong");
        Assert.True(wrong.Status == HttpStatusCode.BadRequest, wrong.Body);
        Assert.Equal("errors.hrm.policy.exit_reason_unknown", wrong.Json.GetProperty("errors").GetProperty("parameters.entitlement.excludedExitReasons")[0].GetString());
        var made = await CreateAsync("misconduct");
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);

        // Changed as a draft: refused in the same words. A wrong one that is in the draft all the same (from a pack, or from before this rule) is refused when it should take effect.
        var draft = made.Json.GetProperty("versions")[0];
        var id = draft.GetProperty("id").GetGuid();
        var edited = await _h.PutAsync(r.Pay.Hr, $"/api/hrm/policy-versions/{id}/parameters", new { parameters = With(Parameters(r), ["nobody_knows"]), rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Contains("errors.hrm.policy.exit_reason_unknown", edited.Body, StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.policy_versions set parameters = jsonb_set(parameters, '{entitlement,excludedExitReasons}', '[\"nobody_knows\"]') where id = $1", Ct, id);
        var from = Iso(r.Pay.Today.AddDays(1));
        var refused = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/policy-versions/{id}/activate", new { effectiveFrom = from, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, true), (refused.Status, refused.Body.Contains("errors.hrm.policy.exit_reason_unknown", StringComparison.Ordinal)));
        await _h.ExecAsync("update hrm.policy_versions set parameters = jsonb_set(parameters, '{entitlement,excludedExitReasons}', '[\"misconduct\"]') where id = $1", Ct, id);
        var active = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/policy-versions/{id}/activate", new { effectiveFrom = from, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(active.Status == HttpStatusCode.OK, active.Body);
    }

    private static System.Text.Json.Nodes.JsonNode With(object parameters, string[] reasons)
    {
        var node = JsonSerializer.SerializeToNode(parameters)!;
        node["entitlement"]!["excludedExitReasons"] = JsonSerializer.SerializeToNode(reasons);
        return node;
    }
}
