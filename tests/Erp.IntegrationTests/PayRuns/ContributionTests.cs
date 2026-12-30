using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// The contribution mechanism of slice S1.37a through the real API, the real payroll job and a real PostgreSQL (FR-HRM-PAY-20, -21, -02, FR-XM-05, GHR-06): a
/// fixed-base scheme with a ceiling, a provincial scheme on flagged components read by the region of the work location, and a provident fund; the registration decides
/// who contributes; the summary per scheme and region and the "who may be missing" list; a rate change is a new table version from a date; a component no scheme pays
/// into leaves the employee incomplete; a scheme that needs no registration number raises no flag for a registration without one.
/// <para><b>Every scheme, table, region and number here is FICTIONAL and for tests only</b> (schemes <c>test_*</c>, tables <c>test.*</c>, regions <c>TA</c> and <c>TB</c>);
/// none stands for any law, rate, base, ceiling or eligibility rule (AS-4, R-002, R-239). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ContributionTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] BaseFlag = ["test_base"];
    private static readonly string[] Scanned = ["src", "packs", "tools"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Period(Guid Id, DateOnly Start, DateOnly End);

    /// <summary>The rig: two past periods, a BASIC earning flagged test_base, the shares' components, a structure with all of them, two locations in regions TA and TB.</summary>
    private sealed record Rig(
        PayRunRig Pay, Period P1, Period P2, string Tag, Guid Basic, (Guid Id, string Code) EobiEe, (Guid Id, string Code) EobiEr, (Guid Id, string Code) ProvEr,
        (Guid Id, string Code) PfEe, (Guid Id, string Code) PfEr, Guid Structure, Guid InTa, Guid InTb);

    private async Task<Rig> RigAsync(bool withStructure = true)
    {
        var pay = await PayRunRig.CreateAsync(_h, fx);
        var p2 = new Period(pay.Period.Id, pay.Period.Start, pay.Period.End);
        var before = p2.Start.AddDays(-1);
        var taxYear = before.Month >= 7 ? before.Year : before.Year - 1;
        var generated = await _h.PostAsync(pay.Manager, $"/api/hrm/pay-groups/{pay.Group}/periods/generate", new { taxYear }, Ct);
        Assert.True(generated.Status is HttpStatusCode.Created or HttpStatusCode.Conflict, generated.Body); // the earlier tax year when the target month starts one
        var p1Id = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date <= $2 and end_date >= $2", Ct, pay.Group, before);
        var p1 = new Period(p1Id, await _h.ScalarAsync<DateOnly>("select start_date from hrm.pay_periods where id = $1", Ct, p1Id), before);
        var from = p1.Start.AddDays(-400);
        var basic = await pay.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_base = true } });
        object Share() => new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, contribution = true } };
        var eobiEe = await pay.ComponentAsync("deduction", 10, Share());
        var eobiEr = await pay.ComponentAsync("employer_contribution", 11, Share());
        var provEr = await pay.ComponentAsync("employer_contribution", 12, Share());
        var pfEe = await pay.ComponentAsync("deduction", 13, Share());
        var pfEr = await pay.ComponentAsync("employer_contribution", 14, Share());
        var structure = withStructure
            ? await pay.StructureAsync(from, (basic.Id, 1, null, null), (eobiEe.Id, 10, null, null), (eobiEr.Id, 11, null, null), (provEr.Id, 12, null, null), (pfEe.Id, 13, null, null), (pfEr.Id, 14, null, null))
            : Guid.Empty;
        var ta = await LocationAsync(pay, "TA");
        var tb = await LocationAsync(pay, "TB");
        return new Rig(pay, p1, p2, Guid.NewGuid().ToString("N")[..6], basic.Id, eobiEe, eobiEr, provEr, pfEe, pfEr, structure, ta, tb);
    }

    /// <summary>A location of the rig's branch in a TEST ONLY region.</summary>
    private async Task<Guid> LocationAsync(PayRunRig pay, string region)
    {
        var id = (Guid)(await _h.RowAsync("org.locations", pay.Company, new Dictionary<string, object?> { ["branch_id"] = pay.Place.Branch }, Ct))["id"]!;
        await _h.ExecAsync("update org.locations set region_code = $2, row_version = row_version + 1 where id = $1", Ct, id, region);
        return id;
    }

    /// <summary>A TEST ONLY table version of the company in force from the date, written whole in one transaction (rows: fixed amount, rate, region key).</summary>
    private async Task<Guid> TableAsync(Guid company, string code, string kind, DateOnly from, params (decimal? Fixed, decimal? Rate, string? Key)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $4, '{"en": "TEST ONLY fictional contribution table"}'::jsonb, $5, now(), $1, now(), $1)
            """, Ct, id, code, company, kind, from);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, fixed_amount, rate, key, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Fixed, row.Rate, row.Key);
        }

        await tx.CommitAsync(Ct);
        return id;
    }

    /// <summary>
    /// TEST ONLY schemes and tables (fictional values): test_eobi a fixed base 30,000 capped at 25,000, employee 1%, employer 5%, suggested for permanent employees;
    /// test_pessi provincial on components flagged test_base, employer 6% in TA and 7% in TB; test_pf a provident fund on test_base, 10% each, no number required.
    /// </summary>
    private async Task<Dictionary<string, Guid>> SchemesAsync(Rig r)
    {
        var from = r.P1.Start;
        var t = r.Tag;
        var tables = new Dictionary<string, Guid>
        {
            ["base"] = await TableAsync(r.Pay.Company, $"test.eobi_base_{t}", "lookup", from, (30_000m, null, null)),
            ["ceiling"] = await TableAsync(r.Pay.Company, $"test.eobi_ceiling_{t}", "ceiling", from, (25_000m, null, null)),
            ["ee"] = await TableAsync(r.Pay.Company, $"test.eobi_ee_{t}", "rate", from, (null, 0.01m, null)),
            ["er"] = await TableAsync(r.Pay.Company, $"test.eobi_er_{t}", "rate", from, (null, 0.05m, null)),
            ["prov"] = await TableAsync(r.Pay.Company, $"test.pessi_er_{t}", "rate", from, (null, 0.06m, "TA"), (null, 0.07m, "TB")),
            ["pf"] = await TableAsync(r.Pay.Company, $"test.pf_rate_{t}", "rate", from, (null, 0.10m, null)),
        };
        var policyFrom = r.Pay.Today.AddYears(-3);
        await _h.ActivePolicyAsync(r.Pay.Hr, r.Pay.Company, "contribution_scheme", new
        {
            purpose = "statutory", provincial = false,
            @base = new { method = "table", table = $"test.eobi_base_{t}", proRata = "none" },
            ceiling = new { method = "table", table = $"test.eobi_ceiling_{t}", proRata = "none" },
            employee = new { method = "rate", rateTable = $"test.eobi_ee_{t}", component = r.EobiEe.Code },
            employer = new { method = "rate", rateTable = $"test.eobi_er_{t}", component = r.EobiEr.Code },
            rounding = new { unit = 1, mode = "half_up" },
            registrationNumberRequired = true,
            eligibility = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } },
        }, policyFrom, Ct, "test_eobi");
        await _h.ActivePolicyAsync(r.Pay.Hr, r.Pay.Company, "contribution_scheme", new
        {
            purpose = "statutory", provincial = true,
            @base = new { method = "components", include = BaseFlag },
            ceiling = new { method = "none" },
            employee = new { method = "none" },
            employer = new { method = "rate", rateTable = $"test.pessi_er_{t}", component = r.ProvEr.Code },
            rounding = new { unit = 1, mode = "half_up" },
            registrationNumberRequired = true,
        }, policyFrom, Ct, "test_pessi");
        await _h.ActivePolicyAsync(r.Pay.Hr, r.Pay.Company, "contribution_scheme", new
        {
            purpose = "provident_fund", provincial = false,
            @base = new { method = "components", include = BaseFlag },
            ceiling = new { method = "none" },
            employee = new { method = "rate", rateTable = $"test.pf_rate_{t}", component = r.PfEe.Code },
            employer = new { method = "rate", rateTable = $"test.pf_rate_{t}", component = r.PfEr.Code },
            rounding = new { unit = 0.01, mode = "half_up" },
            registrationNumberRequired = false,
        }, policyFrom, Ct, "test_pf");
        return tables;
    }

    private async Task RegisterAsync(Rig r, Guid employment, string scheme, DateOnly from, bool applicable = true, string? number = null)
    {
        var answer = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/employments/{employment}/statutory-registrations", new
        {
            scheme, isApplicable = applicable, exemptionReason = applicable ? null : "TEST exempt", registrationNo = number, validFrom = Iso(from),
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
    }

    private static async Task<Guid> CalculateAsync(Rig r, Period p)
    {
        var run = await r.Pay.RunAsync(p.Id);
        await r.Pay.AskAsync(run);
        await r.Pay.RunJobsAsync();
        return run;
    }

    private async Task<(decimal Amount, decimal? Units, decimal? Rate)> LineAsync(Guid run, Guid employment, Guid component)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var read = new NpgsqlCommand("""
            select l.amount, l.units, l.rate from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id
            where r.pay_run_id = $1 and r.employment_id = $2 and l.component_id = $3
            """, c);
        read.Parameters.Add(new NpgsqlParameter { Value = run });
        read.Parameters.Add(new NpgsqlParameter { Value = employment });
        read.Parameters.Add(new NpgsqlParameter { Value = component });
        await using var x = await read.ExecuteReaderAsync(Ct);
        Assert.True(await x.ReadAsync(Ct), $"no line of {component}");
        return (x.GetDecimal(0), x.IsDBNull(1) ? null : x.GetDecimal(1), x.IsDBNull(2) ? null : x.GetDecimal(2));
    }

    private Task<decimal> ResultAsync(Guid run, Guid employment, string column) =>
        _h.ScalarAsync<decimal>($"select {column} from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    [Fact]
    public async Task FR_HRM_PAY_20_FR_HRM_PAY_02_three_test_schemes_give_the_hand_worked_shares_a_move_to_the_other_region_changes_the_rate_from_that_period_only()
    {
        var r = await RigAsync();
        await SchemesAsync(r);
        var hired = r.P1.Start.AddDays(-60);
        var a = await r.Pay.HireAsync(hired, r.InTa); // registered for every scheme, works in TA, moves to TB from period 2
        var b = await r.Pay.HireAsync(hired, r.InTa); // no registration at all
        var c = await r.Pay.HireAsync(hired, r.InTa); // exempt from test_eobi only
        foreach (var e in new[] { a, b, c })
        {
            await r.Pay.PayAsync(e, r.Structure, hired, (r.Basic, 40_000m));
        }

        await RegisterAsync(r, a, "test_eobi", hired, number: "TEST-" + r.Tag);
        await RegisterAsync(r, a, "test_pessi", hired, number: "TEST-P-" + r.Tag);
        await RegisterAsync(r, a, "test_pf", hired);
        await RegisterAsync(r, c, "test_eobi", hired, applicable: false);
        var moved = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/employments/{a}/events", new
        {
            kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(r.P2.Start), assignment = new { locationId = r.InTb },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, a),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);

        var run1 = await CalculateAsync(r, r.P1);
        var run2 = await CalculateAsync(r, r.P2);
        foreach (var run in new[] { run1, run2 })
        {
            var summary = await r.Pay.SummaryAsync(run);
            Assert.True(summary.GetProperty("status").GetString() == "calculated", summary.ToString());
        }

        // By hand (TEST ONLY): test_eobi base 30,000 capped at 25,000: employee 1% = 250, employer 5% = 1,250. test_pessi on BASIC 40,000: TA 6% = 2,400,
        // TB 7% = 2,800. test_pf on BASIC 40,000: 10% = 4,000 each. Net 40,000 - 250 - 4,000 = 35,750.
        Assert.Equal((250m, (decimal?)25_000m, (decimal?)0.01m), await LineAsync(run1, a, r.EobiEe.Id));
        Assert.Equal((1_250m, (decimal?)25_000m, (decimal?)0.05m), await LineAsync(run1, a, r.EobiEr.Id));
        Assert.Equal((2_400m, (decimal?)40_000m, (decimal?)0.06m), await LineAsync(run1, a, r.ProvEr.Id));
        Assert.Equal((2_800m, (decimal?)40_000m, (decimal?)0.07m), await LineAsync(run2, a, r.ProvEr.Id)); // TB from period 2 only
        Assert.Equal(4_000m, (await LineAsync(run2, a, r.PfEe.Id)).Amount);
        Assert.Equal(4_000m, (await LineAsync(run2, a, r.PfEr.Id)).Amount);
        Assert.Equal(35_750m, await ResultAsync(run1, a, "net"));
        Assert.Equal(1_250m + 2_400m + 4_000m, await ResultAsync(run1, a, "employer_cost"));
        Assert.Equal(1_250m + 2_800m + 4_000m, await ResultAsync(run2, a, "employer_cost"));

        // No registration, or exempt: nothing is contributed (never incomplete), the reason is in the trace.
        foreach (var component in new[] { r.EobiEe.Id, r.EobiEr.Id, r.ProvEr.Id, r.PfEe.Id, r.PfEr.Id })
        {
            Assert.Equal(0m, (await LineAsync(run2, b, component)).Amount);
            Assert.Equal(0m, (await LineAsync(run2, c, component)).Amount);
        }

        Assert.Equal(40_000m, await ResultAsync(run2, b, "net"));
        var traceOf = async (Guid employment) =>
        {
            var id = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run2, employment);
            var trace = await _h.GetAsync(r.Pay.Manager, $"/api/hrm/pay-results/{id}/trace", Ct);
            Assert.True(trace.Status == HttpStatusCode.OK, trace.Body);
            return trace.Json.GetProperty("trace").GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "statutory:contribution").Select(s => s.GetProperty("text").GetString()!).ToList();
        };
        var stepsA = await traceOf(a);
        Assert.Contains(stepsA, s => s.StartsWith("region TB (location ", StringComparison.Ordinal));
        Assert.Contains(stepsA, s => s.StartsWith($"test.pessi_er_{r.Tag} (version ", StringComparison.Ordinal) && s.Contains("[TB]: rate 0.07", StringComparison.Ordinal));
        Assert.Contains(stepsA, s => s.StartsWith("base 30000", StringComparison.Ordinal) && s.Contains(" above the ceiling 25000", StringComparison.Ordinal));
        Assert.Contains(await traceOf(c), s => s.Contains("exempt: TEST exempt", StringComparison.Ordinal));
        Assert.Contains(await traceOf(b), s => s.Contains("no registration", StringComparison.Ordinal));

        // The summary of run 2: per scheme and region, and per employee (only applicable shares).
        var answer = await _h.GetAsync(r.Pay.Manager, $"/api/hrm/pay/contributions?run={run2}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var schemes = answer.Json.GetProperty("schemes").EnumerateArray().ToDictionary(s => s.GetProperty("scheme").GetString()!);
        Assert.Equal(["test_eobi", "test_pessi", "test_pf"], schemes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((250m, 1_250m, 1), (schemes["test_eobi"].GetProperty("employee").GetDecimal(), schemes["test_eobi"].GetProperty("employer").GetDecimal(), schemes["test_eobi"].GetProperty("employees").GetInt32()));
        Assert.Equal(JsonValueKind.Null, schemes["test_pessi"].GetProperty("employee").ValueKind);
        var region = schemes["test_pessi"].GetProperty("regions").EnumerateArray().Single();
        Assert.Equal(("TB", 2_800m), (region.GetProperty("region").GetString(), region.GetProperty("employer").GetDecimal()));
        Assert.Equal("provident_fund", schemes["test_pf"].GetProperty("purpose").GetString());
        Assert.Equal((4_000m, 4_000m), (schemes["test_pf"].GetProperty("employee").GetDecimal(), schemes["test_pf"].GetProperty("employer").GetDecimal()));
        Assert.Equal(3, answer.Json.GetProperty("total").GetInt32());
        var eobiRow = answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("scheme").GetString() == "test_eobi");
        Assert.Equal((a, 25_000m, 0.01m, 0.05m, 250m, 1_250m), (eobiRow.GetProperty("employmentId").GetGuid(), eobiRow.GetProperty("base").GetDecimal(), eobiRow.GetProperty("employeeRate").GetDecimal(),
            eobiRow.GetProperty("employerRate").GetDecimal(), eobiRow.GetProperty("employee").GetDecimal(), eobiRow.GetProperty("employer").GetDecimal()));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and actor_user_id = $1 and 'lines.units' = any(fields)", Ct, r.Pay.Manager));

        // GHR-06: a reader without the salary class sees the schemes, regions and counts, never an amount, base or rate.
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        var masked = await _h.GetAsync(reader, $"/api/hrm/pay/contributions?run={run2}", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        Assert.Equal(3, masked.Json.GetProperty("items").GetArrayLength());
        Assert.All(masked.Json.GetProperty("items").EnumerateArray(), i => Assert.False(i.TryGetProperty("employee", out _) || i.TryGetProperty("base", out _) || i.TryGetProperty("employeeRate", out _)));
        Assert.All(masked.Json.GetProperty("schemes").EnumerateArray(), s => Assert.Equal(JsonValueKind.Null, s.GetProperty("employer").ValueKind));
        Assert.DoesNotContain("25000", Erp.IntegrationTests.Web.Answers.WithoutIds(masked.Body), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct), $"/api/hrm/pay/contributions?run={run2}", Ct)).Status);
        var noUnits = await _h.GetAsync(reader, $"{PayRunRig.Runs}/{run2}/results?employmentId={a}", Ct);
        Assert.True(noUnits.Status == HttpStatusCode.OK, noUnits.Body);
        Assert.All(noUnits.Json.GetProperty("items")[0].GetProperty("lines").EnumerateArray(), l => Assert.False(l.TryGetProperty("units", out _))); // units are salary class now

        // Who may be missing (ruling Q2): b for every scheme (test_eobi also by its eligibility rule), c for the two schemes it has no row of; a is registered.
        var missing = await _h.GetAsync(r.Pay.Hr, $"/api/hrm/pay/contributions/missing?companyId={r.Pay.Company}&asOf={Iso(r.P2.End)}", Ct);
        Assert.True(missing.Status == HttpStatusCode.OK, missing.Body);
        var items = missing.Json.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("employmentId").GetGuid(), i.GetProperty("scheme").GetString()!, string.Join(',', i.GetProperty("reasons").EnumerateArray().Select(x => x.GetString())))).ToList();
        Assert.Contains((b, "test_eobi", "eligibility_rule,pay_structure"), items);
        Assert.Contains((b, "test_pessi", "pay_structure"), items);
        Assert.Contains((b, "test_pf", "pay_structure"), items);
        Assert.Contains((c, "test_pessi", "pay_structure"), items);
        Assert.DoesNotContain(items, i => i.Item1 == a || (i.Item1 == c && i.Item2 == "test_eobi"));
        var one = await _h.GetAsync(r.Pay.Hr, $"/api/hrm/pay/contributions/missing?companyId={r.Pay.Company}&employmentId={c}&scheme=test_pf", Ct);
        Assert.Equal(1, one.Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Pay.Hr, $"/api/hrm/pay/contributions/missing?companyId={Guid.NewGuid()}", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_21_GHR_08_the_preview_recalculates_stored_snapshots_with_new_scheme_and_table_versions_and_writes_nothing()
    {
        var r = await RigAsync();
        var tables = await SchemesAsync(r);
        var hired = r.P1.Start.AddDays(-60);
        var a = await r.Pay.HireAsync(hired, r.InTa);
        var b = await r.Pay.HireAsync(hired, r.InTa); // registered for nothing: nothing changes
        foreach (var e in new[] { a, b })
        {
            await r.Pay.PayAsync(e, r.Structure, hired, (r.Basic, 40_000m));
        }

        await RegisterAsync(r, a, "test_eobi", hired, number: "TEST-" + r.Tag);
        await RegisterAsync(r, a, "test_pf", hired);
        var run1 = await CalculateAsync(r, r.P1);
        var before = await r.Pay.HashesAsync(run1);

        // TEST ONLY new versions: the provident fund rate becomes 12% from period 2 (a new version of its table); a draft of test_eobi takes the employee's share at the employer's 5%.
        await _h.ExecAsync("update hrm.statutory_tables set valid_to = $2, row_version = row_version + 1 where id = $1", Ct, tables["pf"], r.P2.Start);
        var pf2 = await TableAsync(r.Pay.Company, $"test.pf_rate_{r.Tag}", "rate", r.P2.Start, (null, 0.12m, null));
        var eobi = await _h.ScalarAsync<Guid>("select id from hrm.policies where company_id = $1 and code = 'test_eobi'", Ct, r.Pay.Company);
        var draft = await _h.PostAsync(r.Pay.Hr, $"/api/hrm/policies/{eobi}/versions", new
        {
            parameters = new
            {
                purpose = "statutory", provincial = false,
                @base = new { method = "table", table = $"test.eobi_base_{r.Tag}", proRata = "none" },
                ceiling = new { method = "table", table = $"test.eobi_ceiling_{r.Tag}", proRata = "none" },
                employee = new { method = "rate", rateTable = $"test.eobi_er_{r.Tag}", component = r.EobiEe.Code },
                employer = new { method = "rate", rateTable = $"test.eobi_er_{r.Tag}", component = r.EobiEr.Code },
                rounding = new { unit = 1, mode = "half_up" },
                registrationNumberRequired = true,
            },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var version = draft.Json.GetProperty("id").GetGuid();

        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_results.read", "hrm.policies.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, r.Pay.Today.AddDays(-1), null, Ct);
        var answer = await _h.PostAsync(viewer, "/api/hrm/pay/contributions/preview", new { runId = run1, versionIds = new[] { version, pf2 } }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);

        // By hand (TEST ONLY): test_eobi employee 25,000 x 1% = 250 becomes 25,000 x 5% = 1,250; test_pf 40,000 x 10% = 4,000 becomes 40,000 x 12% = 4,800 for both shares.
        decimal? Line(Guid employment, string code, string which) => answer.Json.GetProperty("employees").EnumerateArray().Single(x => x.GetProperty("employmentId").GetGuid() == employment)
            .GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("component").GetString() == code).GetProperty(which) is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;
        Assert.Equal((250m, 1_250m), (Line(a, r.EobiEe.Code, "old")!.Value, Line(a, r.EobiEe.Code, "new")!.Value));
        Assert.Equal((1_250m, 1_250m), (Line(a, r.EobiEr.Code, "old")!.Value, Line(a, r.EobiEr.Code, "new")!.Value));
        Assert.Equal((4_000m, 4_800m), (Line(a, r.PfEe.Code, "old")!.Value, Line(a, r.PfEe.Code, "new")!.Value));
        Assert.Equal((4_000m, 4_800m), (Line(a, r.PfEr.Code, "old")!.Value, Line(a, r.PfEr.Code, "new")!.Value));
        Assert.Equal((0m, 0m), (Line(b, r.PfEe.Code, "old")!.Value, Line(b, r.PfEe.Code, "new")!.Value)); // not registered: still nothing
        var total = answer.Json.GetProperty("totals").EnumerateArray().Single(t => t.GetProperty("component").GetString() == r.PfEe.Code);
        Assert.Equal(800m, total.GetProperty("difference").GetDecimal());

        // Nothing is written: the run's snapshots, results and traces are as they were; the answer is in the access log.
        var after = await r.Pay.HashesAsync(run1);
        Assert.Equal(before.OrderBy(x => x.Key).Select(x => x.Value), after.OrderBy(x => x.Key).Select(x => x.Value));
        Assert.Equal(250m, (await LineAsync(run1, a, r.EobiEe.Id)).Amount);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and actor_user_id = $1 and 'contributions' = any(fields)", Ct, viewer));

        // Refusals: an unknown version, a run not calculated, a caller without the right to read policies.
        var unknown = await _h.PostAsync(viewer, "/api/hrm/pay/contributions/preview", new { runId = run1, versionIds = new[] { Guid.CreateVersion7() } }, Ct);
        Assert.Equal("errors.hrm.pay.contribution.preview_version_unknown", unknown.Json.GetProperty("errors").GetProperty("versionIds")[0].GetString());
        var fresh = await r.Pay.RunAsync(r.P2.Id);
        var notCalculated = await _h.PostAsync(viewer, "/api/hrm/pay/contributions/preview", new { runId = fresh, versionIds = new[] { pf2 } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, notCalculated.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Pay.Manager, "/api/hrm/pay/contributions/preview", new { runId = run1, versionIds = new[] { pf2 } }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_21_FR_XM_05_a_rate_change_is_a_new_table_version_from_its_date_and_the_used_version_refuses_change()
    {
        var r = await RigAsync();
        var tables = await SchemesAsync(r);
        var hired = r.P1.Start.AddDays(-60);
        var a = await r.Pay.HireAsync(hired, r.InTa);
        await r.Pay.PayAsync(a, r.Structure, hired, (r.Basic, 40_000m));
        await RegisterAsync(r, a, "test_eobi", hired, number: "TEST-" + r.Tag);
        var run1 = await CalculateAsync(r, r.P1);
        Assert.Equal(250m, (await LineAsync(run1, a, r.EobiEe.Id)).Amount);

        // The used version refuses a change of its rate, for every login.
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
            var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.statutory_table_rows set rate = 0.02 where table_id = $1", Ct, tables["ee"]));
            Assert.Equal("ck_statutory_table_fixed", e.ConstraintName);
        }

        // TEST ONLY: the employee's rate becomes 2% from period 2: the old version ends there and a new one starts.
        await _h.ExecAsync("update hrm.statutory_tables set valid_to = $2, row_version = row_version + 1 where id = $1", Ct, tables["ee"], r.P2.Start);
        await TableAsync(r.Pay.Company, $"test.eobi_ee_{r.Tag}", "rate", r.P2.Start, (null, 0.02m, null));
        var run2 = await CalculateAsync(r, r.P2);
        Assert.Equal(250m, (await LineAsync(run1, a, r.EobiEe.Id)).Amount); // period 1 keeps its result
        Assert.Equal((500m, (decimal?)25_000m, (decimal?)0.02m), await LineAsync(run2, a, r.EobiEe.Id));
    }

    [Fact]
    public async Task FR_HRM_PAY_20_a_contribution_component_no_scheme_pays_into_leaves_the_employee_incomplete_never_zero()
    {
        var r = await RigAsync();
        var hired = r.P1.Start.AddDays(-60);
        var a = await r.Pay.HireAsync(hired, r.InTa);
        await r.Pay.PayAsync(a, r.Structure, hired, (r.Basic, 40_000m));
        var run = await CalculateAsync(r, r.P1);
        var summary = await r.Pay.SummaryAsync(run);
        Assert.NotEqual("calculated", summary.GetProperty("status").GetString());
        Assert.Contains(ContributionCalculation.NoScheme, summary.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
    }

    [Fact]
    public async Task FR_HRM_PAY_11_FR_HRM_PAY_20_validation_warns_of_a_missing_number_only_when_required_and_of_registrations_and_pay_that_disagree()
    {
        var r = await RigAsync();
        await SchemesAsync(r);
        var hired = r.P1.Start.AddDays(-60);
        var required = await r.Pay.HireAsync(hired, r.InTa);
        var notRequired = await r.Pay.HireAsync(hired, r.InTa);
        foreach (var e in new[] { required, notRequired })
        {
            await r.Pay.PayAsync(e, r.Structure, hired, (r.Basic, 40_000m));
        }

        await RegisterAsync(r, required, "test_eobi", hired); // test_eobi requires a number
        await RegisterAsync(r, notRequired, "test_pf", hired); // test_pf does not

        // Review S1.37a finding 1: registered for test_eobi with a number, but paid on a structure without its components (nothing would be contributed), and
        // registered for every scheme on the full structure (no flag).
        var basicOnly = await r.Pay.StructureAsync(r.P1.Start.AddDays(-400), (r.Basic, 1, null, null));
        var noComponent = await r.Pay.HireAsync(hired, r.InTa);
        await r.Pay.PayAsync(noComponent, basicOnly, hired, (r.Basic, 40_000m));
        await RegisterAsync(r, noComponent, "test_eobi", hired, number: "TEST-N-" + r.Tag);
        var complete = await r.Pay.HireAsync(hired, r.InTa);
        await r.Pay.PayAsync(complete, r.Structure, hired, (r.Basic, 40_000m));
        foreach (var scheme in new[] { "test_eobi", "test_pessi", "test_pf" })
        {
            await RegisterAsync(r, complete, scheme, hired, number: "TEST-C-" + scheme[5..] + "-" + r.Tag);
        }

        var run = await CalculateAsync(r, r.P1);
        var validated = await _h.PostAsync(r.Pay.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        var flags = async (Guid e) => await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, e);
        Assert.Contains(PayFlags.MissingStatutoryId, await flags(required));
        Assert.DoesNotContain(PayFlags.MissingStatutoryId, await flags(notRequired));
        Assert.Contains(PayFlags.ContributionNotRegistered, await flags(notRequired)); // test_eobi and test_pessi components in the pay, no row of either
        Assert.Contains(PayFlags.ContributionComponentMissing, await flags(noComponent));
        Assert.DoesNotContain(PayFlags.ContributionNotRegistered, await flags(noComponent));
        var clean = await flags(complete);
        Assert.DoesNotContain(PayFlags.ContributionNotRegistered, clean);
        Assert.DoesNotContain(PayFlags.ContributionComponentMissing, clean);
        Assert.DoesNotContain(PayFlags.MissingStatutoryId, clean);

        // The "who may be missing" list names the registered employee whose structure carries none of the scheme's components.
        var missing = await _h.GetAsync(r.Pay.Hr, $"/api/hrm/pay/contributions/missing?companyId={r.Pay.Company}&employmentId={noComponent}&asOf={Iso(r.P1.End)}", Ct);
        Assert.True(missing.Status == HttpStatusCode.OK, missing.Body);
        var item = missing.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("scheme").GetString() == "test_eobi");
        Assert.Equal("structure_missing", item.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public void FR_HRM_PAY_21_no_contribution_value_is_in_the_migrations_the_seeds_or_the_packs()
    {
        // AS-4, R-239: no migration, seed or pack creates a contribution scheme or a statutory table; the type has no default of any parameter.
        var root = Erp.CodeGen.RepositoryRoot.Find(AppContext.BaseDirectory);
        var files = Scanned.SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".sql", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("node_modules", StringComparison.Ordinal))
            .Where(f => !f.Contains("/packs/country-pk/", StringComparison.Ordinal)) // the Pakistan pack's sourced draft (S1.54a, R-460) is checked by PakistanStatutoryPackTests; the product owner ruled it final for this build
            .ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"insert\s+into\s+hrm\.statutory_table", System.Text.RegularExpressions.RegexOptions.IgnoreCase), file);
            Assert.False(text.Contains("\"contribution_scheme:", StringComparison.Ordinal), file); // a pack policy object of the type
            Assert.False(text.Contains("insert into hrm.employment_statutory_registrations", StringComparison.OrdinalIgnoreCase), file);
        }

        var manifest = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/policy-types.json"));
        using var doc = JsonDocument.Parse(manifest);
        var type = doc.RootElement.GetProperty("types").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "contribution_scheme");
        Assert.DoesNotContain("\"default\"", type.GetRawText(), StringComparison.Ordinal);
    }
}
