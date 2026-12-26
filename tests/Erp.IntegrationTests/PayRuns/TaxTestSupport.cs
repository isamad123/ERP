using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>A pay period of the tax rig's tax year.</summary>
internal sealed record Period(int No, Guid Id, DateOnly Start, DateOnly End);

/// <summary>A pay rig with the twelve periods of the tax year before the rig's own (all in the past), a BASIC earning flagged taxable and a TAX deduction flagged statutory and income_tax.</summary>
internal sealed record TaxRig(PayRunRig Rig, int TaxYear, IReadOnlyList<Period> Periods, Guid Basic, Guid Tax, Guid Structure);

/// <summary>
/// Shared set-up of the income tax tests (S1.36a, moved here by S1.36b). <b>Every table, rule and number here is FICTIONAL and for tests only</b> (codes
/// <c>test.*</c>); none stands for any law (AS-4, R-002, R-235).
/// </summary>
internal static class TaxTestSupport
{
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Types = ["permanent", "consultant"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public static async Task<TaxRig> RigAsync(AccessHarness h, TenancyFixture fx, bool thisMonth = false)
    {
        var rig = await PayRunRig.CreateAsync(h, fx, thisMonth: thisMonth);
        var taxYear = (rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1) - (thisMonth ? 0 : 1);
        if (!thisMonth) // S1.82a: the tax year of the clock's own month was generated with the rig
        {
            var generated = await h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear }, Ct);
            Assert.True(generated.Status == HttpStatusCode.Created, generated.Body);
        }

        var periods = new List<Period>();
        await using (var c = await h.OwnerAsync(null, Ct))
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
        var tax = await rig.ComponentAsync("deduction", 9, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } });
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null), (tax.Id, 9, null, null));
        return new TaxRig(rig, taxYear, periods, basic.Id, tax.Id, structure);
    }

    /// <summary>A one-time TEST earning flagged taxable whose version carries the irregular kind (the pack's code, here <c>test_*</c>).</summary>
    public static async Task<Guid> IrregularComponentAsync(TaxRig t, string kind)
    {
        var from = t.Periods[0].Start.AddDays(-400);
        var c = await t.Rig.ComponentAsync("earning", 2, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { taxable = true }, taxTreatment = kind }, oneTime: true);
        return c.Id;
    }

    /// <summary>
    /// TEST ONLY, fictional slab table in force from the date, written whole in one transaction (a version dated on or before today is fixed at once and takes
    /// rows only with itself): 0 to 600,000 nothing; 5% of the excess to 1,200,000; then 30,000 plus 15% of the excess.
    /// </summary>
    public static async Task<(Guid Id, string Code)> SlabAsync(AccessHarness h, Guid? company, DateOnly from, string? code = null, decimal topRate = 0.15m)
    {
        code ??= "test.slab_" + Guid.NewGuid().ToString("N")[..8];
        var rows = new (int Seq, decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate)[] { (1, 0m, 600_000m, 0m, 0m), (2, 600_000m, 1_200_000m, 0m, 0.05m), (3, 1_200_000m, null, 30_000m, topRate) };
        return (await TableAsync(h, company, from, code, "slab", rows), code);
    }

    /// <summary>TEST ONLY, fictional table of kind rate (one row) or ceiling (one row with a fixed amount).</summary>
    public static async Task<(Guid Id, string Code)> SingleAsync(AccessHarness h, Guid? company, DateOnly from, string kind, decimal value, string? code = null)
    {
        code ??= "test." + kind + "_" + Guid.NewGuid().ToString("N")[..8];
        var row = kind == "rate" ? (1, (decimal?)null, (decimal?)null, (decimal?)null, (decimal?)value) : (1, null, null, value, null);
        return (await TableAsync(h, company, from, code, kind, [row]), code);
    }

    private static async Task<Guid> TableAsync(AccessHarness h, Guid? company, DateOnly from, string code, string kind, (int Seq, decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $5, '{"en": "TEST ONLY fictional table"}'::jsonb, $4, now(), $1, now(), $1)
            """, Ct, id, code, company, from, kind);
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, currency_code, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, null, $7, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, row.Seq, row.Lower, row.Upper, row.Fixed, row.Rate);
        }

        await tx.CommitAsync(Ct);
        return id;
    }

    /// <summary>
    /// A TEST ONLY tax rule (fictional choices) assigned to every permanent employee of the company from long ago. Without <paramref name="irregular"/> it names
    /// no irregular kind and taxes arrears of an earlier year in the month (TEST choice).
    /// </summary>
    public static async Task<Guid> RuleAsync(AccessHarness h, PayRunRig rig, string slab, string tableDate = "tax_year_start", object? irregular = null, object[]? credits = null)
    {
        var from = rig.Today.AddYears(-5);
        var (policy, _) = await h.ActivePolicyAsync(rig.Hr, rig.Company, "tax_rule", new
        {
            taxYearStartMonth = 7,
            tableDate,
            slabTable = slab,
            @base = new { include = Taxable },
            projection = "remaining_months_equal",
            credits = credits ?? [],
            surcharge = new { method = "none" },
            minimumTax = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
            refundsInMonth = false,
            refundAtTrueUp = true,
            irregularPayments = irregular ?? new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
        }, from, Ct, "test_tax_rule_" + Guid.NewGuid().ToString("N")[..6]);
        var set = await h.ActivateSetAsync(rig.Hr, rig.Company, "tax_rule", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Types }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return policy;
    }

    public static Task RuleAsync(AccessHarness h, PayRunRig rig, string slab, string tableDate) => RuleAsync(h, rig, slab, tableDate, null, null);

    public static async Task<Guid> CalculateAsync(TaxRig t, Period p)
    {
        var run = await t.Rig.RunAsync(p.Id);
        await t.Rig.AskAsync(run);
        await t.Rig.RunJobsAsync();
        return run;
    }

    public static Task<decimal> TaxOfAsync(AccessHarness h, TaxRig t, Guid run, Guid employment) => h.ScalarAsync<decimal>("""
        select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id
        where r.pay_run_id = $1 and r.employment_id = $2 and l.component_id = $3
        """, Ct, run, employment, t.Tax);

    /// <summary>A one-time input of the component for the employee in the period (through the pay input service).</summary>
    public static async Task InputAsync(AccessHarness h, TaxRig t, Guid employment, Period p, Guid component, decimal amount)
    {
        var input = await h.PostAsync(t.Rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = employment, payPeriodId = p.Id, componentId = component, amount, sourceType = "bonus" } } }, Ct);
        Assert.True(input.Status is HttpStatusCode.Created or HttpStatusCode.OK, input.Body);
    }
}
