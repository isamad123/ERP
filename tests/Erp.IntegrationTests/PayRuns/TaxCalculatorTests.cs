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
/// The income tax calculator of slice S1.36a through the real API, the real payroll job and a real PostgreSQL (FR-HRM-PAY-17, -21, FR-XM-05, BR-11): twelve monthly
/// runs of a past tax year with a constant salary, a raise in month 7 and a leaver in month 9; an employee without a tax rule is incomplete and the run does not
/// finish; a table version used by a run refuses change and deletion for every login, and a new version applies only from its date.
/// <para><b>Every table, rule and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law (AS-4, R-002, R-235).
/// The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaxCalculatorTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Permanent = ["permanent"];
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

    private sealed record Period(int No, Guid Id, DateOnly Start, DateOnly End);

    /// <summary>A pay rig with the twelve periods of the tax year before the rig's own (all in the past), a BASIC earning flagged taxable and a TAX deduction flagged statutory and income_tax.</summary>
    private sealed record TaxRig(PayRunRig Rig, int TaxYear, IReadOnlyList<Period> Periods, Guid Basic, Guid Tax, Guid Structure);

    private async Task<TaxRig> RigAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var taxYear = (rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1) - 1;
        var generated = await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear }, Ct);
        Assert.True(generated.Status == HttpStatusCode.Created, generated.Body);
        var periods = new List<Period>();
        await using (var c = await _h.OwnerAsync(null, Ct))
        await using (var read = new NpgsqlCommand("select period_no, id, start_date, end_date from hrm.pay_periods where pay_group_id = $1 and tax_year = $2 order by period_no", c))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = rig.Group });
            read.Parameters.Add(new NpgsqlParameter { Value = taxYear });
            await using var r = await read.ExecuteReaderAsync(Ct);
            while (await r.ReadAsync(Ct))
            {
                periods.Add(new Period(r.GetInt32(0), r.GetGuid(1), DateOnly.FromDateTime(r.GetDateTime(2)), DateOnly.FromDateTime(r.GetDateTime(3))));
            }
        }

        Assert.Equal(12, periods.Count);
        var from = periods[0].Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var tax = await rig.ComponentAsync("deduction", 2, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } });
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null), (tax.Id, 2, null, null));
        return new TaxRig(rig, taxYear, periods, basic.Id, tax.Id, structure);
    }

    /// <summary>
    /// TEST ONLY, fictional slab table in force from the date, written whole in one transaction (a version dated on or before today is fixed at once and takes
    /// rows only with itself): 0 to 600,000 nothing; 5% of the excess to 1,200,000; then 30,000 plus 15% of the excess.
    /// </summary>
    private async Task<(Guid Id, string Code)> SlabAsync(Guid company, DateOnly from, string? code = null, decimal topRate = 0.15m)
    {
        code ??= "test.slab_" + Guid.NewGuid().ToString("N")[..8];
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', 'slab', '{"en": "TEST ONLY fictional slabs"}'::jsonb, $4, now(), $1, now(), $1)
            """, Ct, id, code, company, from);
        var rows = new (int Seq, decimal Lower, decimal? Upper, decimal Fixed, decimal Rate)[] { (1, 0m, 600_000m, 0m, 0m), (2, 600_000m, 1_200_000m, 0m, 0.05m), (3, 1_200_000m, null, 30_000m, topRate) };
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, currency_code, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, null, $7, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, row.Seq, row.Lower, row.Upper, row.Fixed, row.Rate);
        }

        await tx.CommitAsync(Ct);
        return (id, code);
    }

    /// <summary>A TEST ONLY tax rule (fictional choices) assigned to every permanent employee of the company from long ago.</summary>
    private async Task RuleAsync(PayRunRig rig, string slab, string tableDate = "tax_year_start")
    {
        var from = rig.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "tax_rule", new
        {
            taxYearStartMonth = 7,
            tableDate,
            slabTable = slab,
            @base = new { include = Taxable },
            projection = "remaining_months_equal",
            credits = Array.Empty<object>(),
            surcharge = new { method = "none" },
            minimumTax = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
            refundsInMonth = false,
            refundAtTrueUp = true,
        }, from, Ct, "test_tax_rule_" + Guid.NewGuid().ToString("N")[..6]);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "tax_rule", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private static async Task<Guid> CalculateAsync(TaxRig t, Period p)
    {
        var run = await t.Rig.RunAsync(p.Id);
        await t.Rig.AskAsync(run);
        await t.Rig.RunJobsAsync();
        return run;
    }

    private Task<decimal> TaxOfAsync(TaxRig t, Guid run, Guid employment) => _h.ScalarAsync<decimal>("""
        select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id
        where r.pay_run_id = $1 and r.employment_id = $2 and l.component_id = $3
        """, Ct, run, employment, t.Tax);

    [Fact]
    public async Task FR_HRM_PAY_17_twelve_monthly_runs_take_the_annual_tax_a_raise_changes_the_remaining_months_and_a_leaver_trues_up_on_exit()
    {
        var t = await RigAsync();
        var rig = t.Rig;
        var (_, slab) = await SlabAsync(rig.Company, t.Periods[0].Start);
        await RuleAsync(rig, slab);
        var hired = t.Periods[0].Start.AddDays(-30);
        var constant = await rig.HireAsync(hired);
        var raised = await rig.HireAsync(hired);
        var leaver = await rig.HireAsync(hired);
        foreach (var e in new[] { constant, raised, leaver })
        {
            await rig.PayAsync(e, t.Structure, hired, (t.Basic, 100_000m));
        }

        var revision = await _h.PostAsync(rig.Manager, $"/api/hrm/employments/{raised}/compensation", new
        {
            structureId = t.Structure, validFrom = Iso(t.Periods[6].Start), reasonCode = "increment",
            lines = new object[] { new { componentId = t.Basic, amount = 150_000m } },
        }, Ct);
        Assert.True(revision.Status == HttpStatusCode.Created, revision.Body);

        var taxes = new Dictionary<Guid, List<decimal>> { [constant] = [], [raised] = [], [leaver] = [] };
        Guid last = Guid.Empty;
        foreach (var p in t.Periods)
        {
            if (p.No == 9)
            {
                // The leaver's exit is recorded by HR in month 9 (accepted at once) with the end of month 9 as last working day: the employment's own
                // separation date is written only by the separation job the day after, so the true-up must come from the accepted separation (review finding 1).
                await rig.SettingAsync("hrm.sep.recorded_exit_needs_approval", false);
                var exit = await _h.PostAsync(rig.Hr, "/api/hrm/separations", new { employmentId = leaver, kind = "termination", lastWorkingDay = Iso(p.End), note = "TEST leaver" }, Ct);
                Assert.True(exit.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, exit.Body);
                Assert.Equal("accepted", exit.Json.GetProperty("status").GetString());
                Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employments where id = $1 and separation_date is not null", Ct, leaver));
            }

            if (p.No == 10)
            {
                // The separation job's work, the day after the last working day: the leaver is no longer in later runs.
                await _h.ExecAsync("update hrm.employments set separation_date = $2, row_version = row_version + 1 where id = $1", Ct, leaver, t.Periods[8].End);
            }

            last = await CalculateAsync(t, p);
            var summary = await rig.SummaryAsync(last);
            Assert.True(summary.GetProperty("status").GetString() == "calculated", summary.ToString());
            foreach (var (e, list) in taxes)
            {
                if (e != leaver || p.No <= 9)
                {
                    list.Add(await TaxOfAsync(t, last, e));
                }
            }
        }

        // By hand (TEST ONLY table): 100,000 x 12 = 1,200,000: 30,000, 2,500 a month.
        Assert.All(taxes[constant], x => Assert.Equal(2_500m, x));
        Assert.Equal(30_000m, taxes[constant].Sum());

        // Raise from month 7: months 1 to 6 take 2,500; month 7: 600,000 + 150,000 x 6 = 1,500,000: 75,000; (75,000 - 15,000) / 6 = 10,000 a month.
        Assert.Equal([2_500m, 2_500m, 2_500m, 2_500m, 2_500m, 2_500m, 10_000m, 10_000m, 10_000m, 10_000m, 10_000m, 10_000m], taxes[raised]);
        Assert.Equal(75_000m, taxes[raised].Sum());

        // Leaver in month 9: 900,000 earned: 15,000; 20,000 taken: the true-up refunds 5,000 (the TEST rule allows a refund at the true-up).
        Assert.Equal(-5_000m, taxes[leaver][^1]);
        Assert.Equal(15_000m, taxes[leaver].Sum());

        // The year-to-date facts of the last result, and the trace names the year-end adjustment, the rule, the table version and its row.
        Assert.Equal(1_500_000m, await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, last, raised));
        Assert.Equal(75_000m, await _h.ScalarAsync<decimal>("select tax_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, last, raised));
        var resultId = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, last, constant);
        var trace = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{resultId}/trace", Ct);
        Assert.True(trace.Status == HttpStatusCode.OK, trace.Body);
        var steps = trace.Json.GetProperty("trace").GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "statutory:income_tax").Select(s => s.GetProperty("text").GetString()!).ToList();
        Assert.Contains(steps, s => s.StartsWith(TaxCalculation.YearEndAdjustment + ": year_end", StringComparison.Ordinal));
        Assert.Contains(steps, s => s.Contains(slab + " (version ", StringComparison.Ordinal) && s.Contains(" row 3 ", StringComparison.Ordinal));
        Assert.Contains(steps, s => s.StartsWith("rule test_tax_rule_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR_HRM_PAY_17_a_person_rehired_in_the_same_company_and_tax_year_keeps_the_earlier_employments_year_to_date()
    {
        var t = await RigAsync();
        var rig = t.Rig;
        var (_, slab) = await SlabAsync(rig.Company, t.Periods[0].Start);
        await RuleAsync(rig, slab);
        var hired = t.Periods[0].Start.AddDays(-30);
        var first = await rig.HireAsync(hired);
        await rig.PayAsync(first, t.Structure, hired, (t.Basic, 100_000m));
        foreach (var p in t.Periods.Take(3))
        {
            Assert.Equal(2_500m, await TaxOfAsync(t, await CalculateAsync(t, p), first));
        }

        // The person leaves at the end of month 3 and is hired again from month 4 (a new employment of the same person in the same company).
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2, row_version = row_version + 1 where id = $1", Ct, first, t.Periods[2].End);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, first);
        var again = await _h.PostAsync(rig.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(t.Periods[3].Start),
            assignment = new { orgUnitId = rig.Place.OrgUnit, branchId = rig.Place.Branch, title = "Officer", payGroupId = rig.Group },
        }, Ct);
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);
        var second = again.Json.GetProperty("id").GetGuid();
        await rig.PayAsync(second, t.Structure, t.Periods[3].Start, (t.Basic, 100_000m));

        // By hand (TEST ONLY): 300,000 earned and 7,500 taken in the first employment; 300,000 + 100,000 + 100,000 x 8 = 1,200,000: 30,000;
        // (30,000 - 7,500) / 9 = 2,500. Without the earlier employment it would be 900,000: 15,000 / 9 = 1,667.
        var run = await CalculateAsync(t, t.Periods[3]);
        Assert.Equal(2_500m, await TaxOfAsync(t, run, second));
        Assert.Equal(400_000m, await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, second));
    }

    [Fact]
    public async Task FR_HRM_PAY_17_without_a_tax_rule_the_employee_is_incomplete_and_the_run_does_not_finish()
    {
        var t = await RigAsync();
        var employment = await t.Rig.HireAsync(t.Periods[0].Start.AddDays(-30));
        await t.Rig.PayAsync(employment, t.Structure, t.Periods[0].Start.AddDays(-30), (t.Basic, 100_000m));
        var run = await CalculateAsync(t, t.Periods[0]);
        var summary = await t.Rig.SummaryAsync(run);
        Assert.NotEqual("calculated", summary.GetProperty("status").GetString());
        Assert.Contains(TaxCalculation.NoRule, summary.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
    }

    [Fact]
    public async Task FR_HRM_PAY_21_FR_XM_05_a_used_table_version_refuses_change_for_every_login_and_a_new_version_applies_only_from_its_date()
    {
        var t = await RigAsync();
        var rig = t.Rig;
        var (v1, slab) = await SlabAsync(rig.Company, t.Periods[0].Start);
        await RuleAsync(rig, slab, tableDate: "period_end");
        var hired = t.Periods[0].Start.AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, t.Structure, hired, (t.Basic, 150_000m));
        var first = await CalculateAsync(t, t.Periods[0]);
        var second = await CalculateAsync(t, t.Periods[1]);

        // By hand (TEST ONLY): 150,000 x 12 = 1,800,000: 30,000 + 15% x 600,000 = 120,000; 10,000 a month.
        Assert.Equal(10_000m, await TaxOfAsync(t, first, employment));
        Assert.Equal(10_000m, await TaxOfAsync(t, second, employment));

        // The version is fixed (effective and used): its rows refuse change and deletion, its header keeps its start and is never deleted, for every login.
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await RefusedAsync(login, "update hrm.statutory_table_rows set rate = 0.2 where table_id = $1 and seq = 3", v1);
            await RefusedAsync(login, "delete from hrm.statutory_table_rows where table_id = $1", v1);
            await RefusedAsync(login, "update hrm.statutory_tables set valid_from = valid_from + 1 where id = $1", v1);
            await RefusedAsync(login, "delete from hrm.statutory_tables where id = $1", v1);
            await RefusedAsync(login, "update hrm.statutory_tables set valid_to = $2 where id = $1", v1, t.Periods[1].Start); // a run of period 2 used it
            await RefusedAsync(login, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, rate, attributes, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), $1, 9, -1000, 0, 0, 0, '{}'::jsonb, now(), $1, now(), $1)
                """, v1); // a row only with the version itself
            await RefusedAsync(login, """
                insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), 'test.other', $1, 'tenant', 'slab', '{"en": "x"}'::jsonb, $2, now(), $1, now(), $1)
                """, rig.Company, t.Periods[1].End); // a new version never starts inside a calculated period
        }

        // A changed law from period 3 (TEST ONLY: the top rate becomes 20%) is a new version from that date: the old one ends there.
        await _h.ExecAsync("update hrm.statutory_tables set valid_to = $2, row_version = row_version + 1 where id = $1", Ct, v1, t.Periods[2].Start);
        var (v2, _) = await SlabAsync(rig.Company, t.Periods[2].Start, slab, topRate: 0.20m);
        var third = await CalculateAsync(t, t.Periods[2]);

        // Periods 1 and 2 keep their results; period 3: 300,000 + 150,000 + 150,000 x 9 = 1,800,000: 30,000 + 20% x 600,000 = 150,000;
        // (150,000 - 20,000) / 10 = 13,000.
        Assert.Equal(10_000m, await TaxOfAsync(t, first, employment));
        Assert.Equal(13_000m, await TaxOfAsync(t, third, employment));
        var resultId = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1", Ct, third);
        var trace = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{resultId}/trace", Ct);
        Assert.Contains($"version {v2}", trace.Body, StringComparison.Ordinal);

        // A version dated in the future that no run used may still be corrected; a new row may fill a gap of a fixed version.
        var (future, _) = await SlabAsync(rig.Company, rig.Today.AddYears(3), "test.future_" + Guid.NewGuid().ToString("N")[..6]);
        await _h.ExecAsync("update hrm.statutory_table_rows set rate = 0.07 where table_id = $1 and seq = 2", Ct, future);
        await _h.ExecAsync("delete from hrm.statutory_table_rows where table_id = $1 and seq = 3", Ct, future);
        await _h.ExecAsync("delete from hrm.statutory_table_rows where table_id = $1", Ct, future);
        await _h.ExecAsync("delete from hrm.statutory_tables where id = $1", Ct, future);
    }

    [Fact]
    public void FR_HRM_PAY_21_no_tax_value_is_in_the_migrations_the_seeds_or_the_packs()
    {
        // AS-4, R-235: the only statutory tables and tax rules anywhere are the tests' fictional test.* ones; no migration, seed or pack creates either.
        var root = Erp.CodeGen.RepositoryRoot.Find(AppContext.BaseDirectory);
        var files = Scanned.SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".sql", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("node_modules", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"insert\s+into\s+hrm\.statutory_table", System.Text.RegularExpressions.RegexOptions.IgnoreCase), file);
            Assert.False(text.Contains("\"tax_rule:", StringComparison.Ordinal), file); // a pack policy object of the type
        }

        // The tax rule type has no default of any parameter.
        var manifest = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/policy-types.json"));
        using var doc = JsonDocument.Parse(manifest);
        var type = doc.RootElement.GetProperty("types").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "tax_rule");
        Assert.DoesNotContain("\"default\"", type.GetRawText(), StringComparison.Ordinal);
    }

    private async Task RefusedAsync(string login, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal("ck_statutory_table_fixed", e.ConstraintName);
    }
}
