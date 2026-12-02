using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.54 part c, gaps G2 and G3 (CR-126 S1.54c detail a to d, g; FR-HRM-PAY-17, -19, -21) through the real API, the payroll job and PostgreSQL: a partly exempt
/// allowance worked out over the tax year and changed by an admin's new policy version; a credit capped by several limits, an income condition and the count of children
/// the employee declared and the verifier verified, changed by an admin's new table version and policy version; the database rule of a declared count.
/// <para><b>Every table, rule, flag, credit kind and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>test_*</c>); none stands for any law (AS-4).
/// Worked by hand on the TEST slab of <see cref="TaxTestSupport.SlabAsync"/> (nothing up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess).
/// The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaxCapTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] BaseFlags = ["test_basic"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>TEST ONLY tax rule parameters (fictional choices) with the given credits and exemptions.</summary>
    private static Dictionary<string, object?> RuleParameters(string slab, object[]? credits = null, object[]? exemptions = null)
    {
        var p = new Dictionary<string, object?>
        {
            ["taxYearStartMonth"] = 7,
            ["tableDate"] = "period_end",
            ["slabTable"] = slab,
            ["base"] = new { include = Taxable },
            ["projection"] = "remaining_months_equal",
            ["credits"] = credits ?? [],
            ["surcharge"] = new { method = "none" },
            ["minimumTax"] = new { method = "none" },
            ["rounding"] = new { unit = 1, mode = "half_up" },
            ["refundsInMonth"] = false,
            ["refundAtTrueUp"] = false,
            ["irregularPayments"] = new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
        };
        if (exemptions is not null)
        {
            p["exemptions"] = exemptions;
        }

        return p;
    }

    private async Task<Guid> AssignRuleAsync(PayRunRig rig, object parameters)
    {
        var from = rig.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "tax_rule", parameters, from, Ct, "test_tax_cap_" + Guid.NewGuid().ToString("N")[..6]);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "tax_rule", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return policy;
    }

    /// <summary>An admin-role HR user makes a new version of the policy and puts it in force from the date (the S1.23 policy API).</summary>
    private async Task NewVersionAsync(PayRunRig rig, Guid policy, object parameters, DateOnly from)
    {
        var draft = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var activated = await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(from), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
    }

    [Fact]
    public async Task FR_HRM_PAY_17_FR_HRM_PAY_21_G2_a_partly_exempt_allowance_is_worked_out_over_the_year_and_an_admins_new_policy_version_is_used_by_the_next_run()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var yearStart = t.Periods[0].Start;
        var from = yearStart.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 3, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { taxable = true, test_basic = true } });
        var medical = await rig.ComponentAsync("earning", 4, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { taxable = true, test_medical = true } });
        var structure = await rig.StructureAsync(from, (basic.Id, 3, null, null), (medical.Id, 4, null, null), (t.Tax, 9, null, null));
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, yearStart);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, rig.Company, yearStart, "rate", 0.10m);
        var (_, cap) = await TaxTestSupport.SingleAsync(_h, rig.Company, yearStart, "ceiling", 50_000m);
        var medicalExemption = new { code = "test_medical", flag = "test_medical", exemptUpTo = new object[] { new { method = "percent_of_base", table = rate, @base = BaseFlags } } };
        var policy = await AssignRuleAsync(rig, RuleParameters(slab, exemptions: [medicalExemption]));
        var hired = yearStart.AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, structure, hired, (basic.Id, 90_000m), (medical.Id, 15_000m));

        // TEST ONLY, by hand: basic 90,000 and medical 15,000 a month. The year: medical 180,000, exempt up to 10% of basic 1,080,000 = 108,000. Taxable 1,260,000 -
        // 108,000 = 1,152,000: 5% x 552,000 = 27,600; month 1 2,300. The facts to date: 105,000 less the exempt part to date (10% x 90,000 = 9,000) = 96,000.
        var first = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal(2_300m, await TaxTestSupport.TaxOfAsync(_h, t, first, employment));
        Assert.Equal(96_000m, await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, employment));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, employment);
        var explained = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{result}/tax-explanation", Ct);
        Assert.True(explained.Status == HttpStatusCode.OK, explained.Body);
        Assert.Equal("108000.00", explained.Json.GetProperty("breakdown").GetProperty("exemptByCap").GetString());
        var trace = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{result}/trace", Ct);
        Assert.Contains("exemption test_medical (flag test_medical)", trace.Body, StringComparison.Ordinal);
        Assert.Contains(rate, trace.Body, StringComparison.Ordinal);

        // An admin-role HR user adds a fixed limit of 50,000 (a TEST ceiling table) by a new policy version from month 2 (no run has calculated month 2, CR-125).
        // Month 2 by hand: exempt the least of 180,000, 108,000 and 50,000 = 50,000. 105,000 + 105,000 + 1,050,000 - 50,000 = 1,210,000: 30,000 + 15% x 10,000 = 31,500;
        // 31,500 - 2,300 = 29,200 over 11 periods = 2,654.55, rounded: 2,655.
        var capped = new { code = "test_medical", flag = "test_medical", exemptUpTo = new object[] { new { method = "percent_of_base", table = rate, @base = BaseFlags }, new { method = "fixed", table = cap } } };
        await NewVersionAsync(rig, policy, RuleParameters(slab, exemptions: [capped]), t.Periods[1].Start);
        var second = await TaxTestSupport.CalculateAsync(t, t.Periods[1]);
        Assert.Equal(2_655m, await TaxTestSupport.TaxOfAsync(_h, t, second, employment));

        // A rule that names an exempt irregular kind it does not treat as slab income is refused when the admin saves it (the check beyond the schema).
        var refused = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters = RuleParameters(slab, exemptions: [new { code = "x", irregularKind = "test_unmapped", exemptUpTo = new object[] { new { method = "fixed", table = cap } } }]) }, Ct);
        Assert.True(refused.Body.Contains(TaxRulePolicy.ExemptionKindTreatment, StringComparison.Ordinal), refused.Body);
    }

    private async Task<Guid> UploadAsync(Guid user, Guid declaration)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("hrm.tax_declarations"), "OwnerType" }, { new StringContent(declaration.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nTEST fee vouchers " + Guid.NewGuid() + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "fees.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>TEST ONLY education credit (reduces income): least of 5% of the fee, 25% of income and an amount per child, only while income is below a limit.</summary>
    private static object Education(string fee, string income, string child, string limit) => new
    {
        kind = "test_education",
        effect = "reduce_income",
        limits = new object[] { new { method = "percent_of_claim", table = fee }, new { method = "percent_of_income", table = income }, new { method = "per_unit", table = child } },
        incomeLimit = new { table = limit, comparison = "below" },
    };

    private async Task<(string Fee, string Income, string Child, string Limit)> EducationTablesAsync(Guid company, DateOnly from)
    {
        var (_, fee) = await TaxTestSupport.SingleAsync(_h, company, from, "rate", 0.05m);
        var (_, income) = await TaxTestSupport.SingleAsync(_h, company, from, "rate", 0.25m);
        var (_, child) = await TaxTestSupport.SingleAsync(_h, company, from, "ceiling", 60_000m);
        var (_, limit) = await TaxTestSupport.SingleAsync(_h, company, from, "ceiling", 1_500_000m);
        return (fee, income, child, limit);
    }

    [Fact]
    public async Task FR_HRM_PAY_19_FR_XM_32_G3_the_employee_declares_the_number_of_children_the_verifier_verifies_it_and_the_next_calculation_caps_the_credit()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var year = rig.Today.Month >= 7 ? rig.Today.Year : rig.Today.Year - 1;
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and tax_year = $2 and period_no = 1", Ct, rig.Group, year);
        var yearStart = new DateOnly(year, 7, 1);
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, yearStart.AddYears(-1));
        var e = await EducationTablesAsync(rig.Company, yearStart.AddYears(-1));
        await AssignRuleAsync(rig, RuleParameters(slab, credits: [Education(e.Fee, e.Income, e.Child, e.Limit)]));
        var hired = yearStart.AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, t.Structure, hired, (t.Basic, 100_000m));
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, employee, employment);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");

        // Before any declaration: 1,200,000: 30,000; 2,500.
        var run = await rig.RunAsync(period);
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // The employee's page names the kinds that need a count; a line of such a kind needs one (1 to 99), another kind never takes one.
        var mine = await _h.GetAsync(employee, "/api/hrm/me/tax-declarations", Ct);
        Assert.Equal("test_education", mine.Json.GetProperty("unitKinds")[0].GetString());
        var path = $"/api/hrm/me/tax-declarations/{year}";
        var created = await _h.PutAsync(employee, path, new { lines = Array.Empty<object>() }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var declaration = created.Json.GetProperty("id").GetGuid();
        var noCount = await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_education", declaredAmount = 2_000_000m, fileIds = Array.Empty<Guid>() } } }, Ct);
        Assert.Equal(TaxDeclarationRules.UnitsRequired, noCount.Json.GetProperty("errors").GetProperty("lines[0].units")[0].GetString());
        var tooMany = await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_education", declaredAmount = 2_000_000m, fileIds = Array.Empty<Guid>(), units = 100 } } }, Ct);
        Assert.Equal(TaxDeclarationRules.UnitsInvalid, tooMany.Json.GetProperty("errors").GetProperty("lines[0].units")[0].GetString());
        var proof = await UploadAsync(employee, declaration);
        var saved = await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_education", declaredAmount = 2_000_000m, fileIds = new[] { proof }, units = 2 } } }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var line = saved.Json.GetProperty("lines")[0];
        Assert.Equal(2, line.GetProperty("declaredUnits").GetInt32());
        var lineId = line.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(employee, path + "/submit", new { }, Ct)).Status);

        // The verifier (never the employee) verifies the amount and the count: a count is needed, never above the declared one.
        var decide = $"/api/hrm/tax-declarations/{declaration}/lines/{lineId}/decide";
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(employee, decide, new { decision = "verify", verifiedAmount = 2_000_000m, verifiedUnits = 2 }, Ct)).Status);
        Assert.Equal(TaxDeclarationRules.UnitsRequired, (await _h.PostAsync(officer, decide, new { decision = "verify", verifiedAmount = 2_000_000m }, Ct)).Json.GetProperty("errors").GetProperty("verifiedUnits")[0].GetString());
        Assert.Equal(TaxDeclarationRules.VerifiedUnitsAboveDeclared, (await _h.PostAsync(officer, decide, new { decision = "verify", verifiedAmount = 2_000_000m, verifiedUnits = 3 }, Ct)).Json.GetProperty("errors").GetProperty("verifiedUnits")[0].GetString());
        var decided = await _h.PostAsync(officer, decide, new { decision = "verify", verifiedAmount = 2_000_000m, verifiedUnits = 2 }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal(2, decided.Json.GetProperty("lines")[0].GetProperty("verifiedUnits").GetInt32());

        // A decided count never changes, and the database refuses a count out of range or a verified count above the declared one, for any login.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.tax_declaration_lines set verified_units = 1 where id = $1", Ct, lineId));
        var other = Guid.CreateVersion7();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("""
            insert into hrm.tax_declaration_lines (id, declaration_id, kind, declared_amount, declared_units, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'test_education', 1, 0, now(), $1, now(), $1)
            """, Ct, other, declaration));
        await _h.ExecAsync("""
            insert into hrm.tax_declaration_lines (id, declaration_id, kind, declared_amount, declared_units, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'test_education', 1, 1, now(), $1, now(), $1)
            """, Ct, other, declaration);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.tax_declaration_lines set status = 'verified', verified_amount = 1, verified_units = 2, decided_by = $2 where id = $1", Ct, other, rig.Manager));
        Assert.Equal("ck_tax_declaration_lines_decided", ex.ConstraintName);
        await _h.ExecAsync("delete from hrm.tax_declaration_lines where id = $1", Ct, other);

        // Verified: the next calculation caps the credit. By hand: limits 5% x 2,000,000 = 100,000, 25% x 1,200,000 = 300,000, 60,000 x 2 = 120,000: 100,000;
        // 1,100,000: 25,000; month 1 25,000 / 12 = 2,083.33, rounded: 2,083.
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(2_083m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));
    }

    [Fact]
    public async Task FR_HRM_PAY_19_FR_HRM_PAY_21_G3_an_admins_new_table_version_and_policy_version_change_the_credit_of_the_next_runs()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var yearStart = t.Periods[0].Start;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, yearStart);
        var e = await EducationTablesAsync(rig.Company, yearStart);
        var (_, lowLimit) = await TaxTestSupport.SingleAsync(_h, rig.Company, yearStart, "ceiling", 1_000_000m);
        var policy = await AssignRuleAsync(rig, RuleParameters(slab, credits: [Education(e.Fee, e.Income, e.Child, e.Limit)]));
        var hired = yearStart.AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, t.Structure, hired, (t.Basic, 100_000m));

        // A verified declaration of the past tax year (fixture data: fee 2,000,000 for 2 children, verified by the payroll manager; the API's own flow is the test above).
        var declaration = Guid.CreateVersion7();
        var line = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.tax_declarations (id, company_id, employment_id, tax_year, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'verified', now(), $5, now(), $5)
            """, Ct, declaration, rig.Company, employment, t.TaxYear, rig.Manager);
        await _h.ExecAsync("""
            insert into hrm.tax_declaration_lines (id, declaration_id, kind, declared_amount, declared_units, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'test_education', 2000000, 2, now(), $3, now(), $3)
            """, Ct, line, declaration, rig.Manager);
        await _h.ExecAsync("update hrm.tax_declaration_lines set status = 'verified', verified_amount = 2000000, verified_units = 2, decided_by = $2, decided_at = now() where id = $1", Ct, line, rig.Manager);

        // Month 1 by hand: the least of 100,000, 300,000 and 120,000 = 100,000: 1,100,000: 25,000; 2,083.
        var first = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal(2_083m, await TaxTestSupport.TaxOfAsync(_h, t, first, employment));

        // An admin lowers the amount per child to 40,000 by a new version of the table from month 2 (placed whole as the S1.36 tests and S1.54a do, since the run is in
        // the past and the service refuses a version already in force: FR-XM-05). Month 2 by hand: 80,000 is the least: 1,120,000: 26,000; 26,000 - 2,083 = 23,917
        // over 11 = 2,174.27, rounded: 2,174.
        await PlaceCeilingAsync(rig.Company, e.Child, t.Periods[1].Start, 40_000m);
        var second = await TaxTestSupport.CalculateAsync(t, t.Periods[1]);
        Assert.Equal(2_174m, await TaxTestSupport.TaxOfAsync(_h, t, second, employment));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, second, employment);
        var traced = (await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{result}/trace", Ct)).Body;
        Assert.True(traced.Contains("per unit 40000.0000 x 2 = 80000.0000", StringComparison.Ordinal), traced);

        // The same admin change through the service is taken for a date ahead (a correction is a new version from a later date).
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var ahead = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new
        {
            code = e.Child, kind = "ceiling", companyId = rig.Company, validFrom = Iso(rig.Today.AddYears(1)), description = new { en = "TEST ONLY per child" },
            rows = new[] { new { seq = 1, fixedAmount = 45_000m } },
        }, Ct);
        Assert.True(ahead.Status == HttpStatusCode.Created, ahead.Body);

        // An admin-role HR user lowers the income limit by a new policy version from month 3 (a TEST ceiling of 1,000,000): 1,200,000 is not below it, so no credit.
        // Month 3 by hand: 30,000 - (2,083 + 2,174) = 25,743 over 10 = 2,574.30, rounded: 2,574.
        await NewVersionAsync(rig, policy, RuleParameters(slab, credits: [Education(e.Fee, e.Income, e.Child, lowLimit)]), t.Periods[2].Start);
        var third = await TaxTestSupport.CalculateAsync(t, t.Periods[2]);
        Assert.Equal(2_574m, await TaxTestSupport.TaxOfAsync(_h, t, third, employment));
    }

    /// <summary>A new version of a TEST ceiling table from the date, ending the version in force there (what the service does for a version it adds).</summary>
    private async Task PlaceCeilingAsync(Guid company, string code, DateOnly from, decimal amount)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, "update hrm.statutory_tables set valid_to = $3, row_version = row_version + 1 where code = $1 and company_id = $2 and valid_to is null and valid_from < $3", Ct, code, company, from);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', 'ceiling', '{"en": "TEST ONLY fictional table"}'::jsonb, $4, now(), $1, now(), $1)
            """, Ct, id, code, company, from);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_table_rows (id, table_id, seq, fixed_amount, attributes, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 1, $3, '{}'::jsonb, now(), $2, now(), $2)
            """, Ct, Guid.CreateVersion7(), id, amount);
        await tx.CommitAsync(Ct);
    }
}
