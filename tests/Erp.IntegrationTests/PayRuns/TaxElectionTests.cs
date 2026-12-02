using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.54 part d, gaps G11 and G12 (CR-126 S1.54d detail c, d; FR-HRM-PAY-17, -18, -19, FR-XM-32) through the API, the real payroll job and PostgreSQL: a recorded,
/// verified election taxes a loss-of-employment payment at the average rate of earlier years (an unverified one changes nothing; nobody verifies one they recorded; a
/// decided election never changes); the taxpayer class is recorded by the daily job, on each declaration decision and on demand, and the slab table follows it; an
/// admin's new threshold table version changes the class and the next calculation.
/// <para><b>Every table, rule, kind and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>test_*</c>); none says how any law taxes anything (AS-4).
/// The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaxElectionTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] Golden = ["test_golden"];
    private static readonly string[] ClassRead = ["hrm.taxpayer_class_records.read"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> UploadAsync(Guid user, string ownerType, Guid owner)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(ownerType), "OwnerType" }, { new StringContent(owner.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nTEST election " + Guid.NewGuid() + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "election.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>TEST ONLY tax rule parameters (fictional choices) with optional elections and class test.</summary>
    private static Dictionary<string, object?> RuleParameters(string slab, object? elections = null, object? taxpayerClass = null, object[]? kinds = null)
    {
        var p = new Dictionary<string, object?>
        {
            ["taxYearStartMonth"] = 7,
            ["tableDate"] = "period_end",
            ["slabTable"] = slab,
            ["base"] = new { include = Taxable },
            ["projection"] = "remaining_months_equal",
            ["credits"] = Array.Empty<object>(),
            ["surcharge"] = new { method = "none" },
            ["minimumTax"] = new { method = "none" },
            ["rounding"] = new { unit = 1, mode = "half_up" },
            ["refundsInMonth"] = false,
            ["refundAtTrueUp"] = false,
            ["irregularPayments"] = new { kinds = kinds ?? [], arrearsOfEarlierYear = new { treatment = "in_month" } },
        };
        if (elections is not null)
        {
            p["elections"] = elections;
        }

        if (taxpayerClass is not null)
        {
            p["taxpayerClass"] = taxpayerClass;
        }

        return p;
    }

    private async Task<Guid> AssignRuleAsync(PayRunRig rig, object parameters)
    {
        var from = rig.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "tax_rule", parameters, from, Ct, "test_tax_elect_" + Guid.NewGuid().ToString("N")[..6]);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "tax_rule", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return policy;
    }

    private async Task NewVersionAsync(PayRunRig rig, Guid policy, object parameters, DateOnly from)
    {
        var draft = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var activated = await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(from), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
    }

    [Fact]
    public async Task FR_HRM_PAY_18_FR_XM_32_G11_a_verified_election_taxes_a_loss_of_employment_payment_at_the_average_rate_and_nobody_verifies_their_own()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, t.Periods[0].Start);
        var elections = new { lossOfEmployment = new { kinds = Golden, precedingYears = 2, method = "mean_of_rates" } };
        var kinds = new object[] { new { kind = "test_golden", treatment = "in_month" } };
        var policy = await AssignRuleAsync(rig, RuleParameters(slab, elections, kinds: kinds));
        var golden = await TaxTestSupport.IrregularComponentAsync(t, "test_golden");
        var hired = t.Periods[0].Start.AddDays(-30);
        var (elected, waiting) = (await rig.HireAsync(hired), await rig.HireAsync(hired));
        foreach (var e in new[] { elected, waiting })
        {
            await rig.PayAsync(e, t.Structure, hired, (t.Basic, 100_000m));
            await TaxTestSupport.InputAsync(_h, t, e, t.Periods[0], golden, 500_000m);
        }

        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var verifier = await _h.UserAsync(Ct, null, "payroll_officer");
        var plain = await _h.UserAsync(Ct, null, "employee");
        var year = t.TaxYear;
        object[] years = [new { taxYear = year - 2, taxableIncome = 1_000_000m, tax = 100_000m }, new { taxYear = year - 1, taxableIncome = 2_000_000m, tax = 300_000m }];

        // Recording needs the permission, proof and the years the rule asks for; a kind the rule does not offer is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years }, Ct)).Status);
        var noProof = await _h.PostAsync(officer, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years, fileIds = Array.Empty<Guid>() }, Ct);
        Assert.Equal("errors.hrm.pay.tax.election.proof_required", noProof.Json.GetProperty("errors").GetProperty("fileIds")[0].GetString());
        var proof = await UploadAsync(officer, "hrm.tax_elections", elected);
        var short_ = await _h.PostAsync(officer, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years = new[] { years[0] }, fileIds = new[] { proof } }, Ct);
        Assert.Equal("errors.hrm.pay.tax.election.years_missing", short_.Json.GetProperty("errors").GetProperty("years")[0].GetString());
        var notOffered = await _h.PostAsync(officer, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "arrears_earlier_years", years, fileIds = new[] { proof } }, Ct);
        Assert.Equal("errors.hrm.pay.tax.election.not_offered", notOffered.Json.GetProperty("title").GetString());
        var recorded = await _h.PostAsync(officer, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years, fileIds = new[] { proof }, note = "TEST written election" }, Ct);
        Assert.True(recorded.Status == HttpStatusCode.Created, recorded.Body);
        var election = recorded.Json.GetProperty("id").GetGuid();
        Assert.Equal("1000000.00", recorded.Json.GetProperty("years")[0].GetProperty("taxableIncome").GetString());
        Assert.Equal("errors.hrm.pay.tax.election.exists", (await _h.PostAsync(officer, $"/api/hrm/employments/{elected}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years, fileIds = new[] { proof } }, Ct)).Json.GetProperty("title").GetString());
        var otherProof = await UploadAsync(officer, "hrm.tax_elections", waiting);
        var unverified = await _h.PostAsync(officer, $"/api/hrm/employments/{waiting}/tax-elections", new { taxYear = year, kind = "loss_of_employment", years, fileIds = new[] { otherProof } }, Ct);
        Assert.True(unverified.Status == HttpStatusCode.Created, unverified.Body);

        // Nobody verifies an election they recorded (FR-XM-32); a second person does, and a decided election never changes or goes (database rule).
        var own = await _h.PostAsync(officer, $"/api/hrm/tax-elections/{election}/decide", new { decision = "verify" }, Ct);
        Assert.Equal("errors.hrm.pay.tax.election.own", own.Json.GetProperty("title").GetString());
        Assert.Equal("errors.hrm.pay.tax.election.reason_required", (await _h.PostAsync(verifier, $"/api/hrm/tax-elections/{election}/decide", new { decision = "reject" }, Ct)).Json.GetProperty("errors").GetProperty("reason")[0].GetString());
        var verified = await _h.PostAsync(verifier, $"/api/hrm/tax-elections/{election}/decide", new { decision = "verify" }, Ct);
        Assert.True(verified.Status == HttpStatusCode.OK, verified.Body);
        Assert.Equal("verified", verified.Json.GetProperty("status").GetString());
        Assert.Equal("errors.hrm.pay.tax.election.not_recorded", (await _h.PostAsync(officer, $"/api/hrm/tax-elections/{election}/withdraw", new { }, Ct)).Json.GetProperty("title").GetString());
        await RefusedAsync("ck_tax_elections_rules", "update hrm.tax_elections set note = 'changed' where id = $1", election);
        await RefusedAsync("ck_tax_elections_rules", "delete from hrm.tax_elections where id = $1", election);
        await RefusedAsync("ck_tax_election_years_frozen", "update hrm.tax_election_years set taxable_income = 1 where election_id = $1", election);
        await RefusedAsync("ck_tax_elections_rules", "update hrm.tax_elections set status = 'verified', decided_by = created_by, decided_at = now() where id = $1",
            unverified.Json.GetProperty("id").GetGuid());
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, proof)); // the written election of a verified one stays

        // TEST ONLY by hand. The verified one: the mean of 100,000/1,000,000 and 300,000/2,000,000 = 0.125 on 500,000: 62,500 apart; 1,200,000 of slab income:
        // 30,000 / 12 = 2,500: 65,000. The unverified one changes nothing: 1,700,000: 30,000 + 15% x 500,000 = 105,000 / 12 = 8,750.
        var first = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal(65_000m, await TaxTestSupport.TaxOfAsync(_h, t, first, elected));
        Assert.Equal(8_750m, await TaxTestSupport.TaxOfAsync(_h, t, first, waiting));
        Assert.Equal(62_500m, await _h.ScalarAsync<decimal>("select separate_tax from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, elected));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, elected);
        var trace = (await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{result}/trace", Ct)).Body;
        Assert.True(trace.Contains("(elected: average rate)", StringComparison.Ordinal) && trace.Contains($"election {election}", StringComparison.Ordinal), trace);

        // An admin-role HR user changes the rule's method by a new version from month 2 (no run has calculated it, CR-125): the years' total 400,000 over 3,000,000 =
        // 0.1333333333 on another 500,000: 66,666.6667; the slab share stays 2,500 (the first payment is out of the slab figures): 69,166.6667, rounded 69,167.
        await NewVersionAsync(rig, policy, RuleParameters(slab, new { lossOfEmployment = new { kinds = Golden, precedingYears = 2, method = "total_tax_over_income" } }, kinds: kinds), t.Periods[1].Start);
        await TaxTestSupport.InputAsync(_h, t, elected, t.Periods[1], golden, 500_000m);
        var second = await TaxTestSupport.CalculateAsync(t, t.Periods[1]);
        Assert.Equal(69_167m, await TaxTestSupport.TaxOfAsync(_h, t, second, elected));

        // Payroll reads the elections (amounts with the salary class); a plain employee cannot.
        var list = await _h.GetAsync(rig.Manager, $"/api/hrm/employments/{elected}/tax-elections", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, list.Status); // the engine's manager role has no election read
        var read = await _h.GetAsync(verifier, $"/api/hrm/tax-election-queue?companyId={rig.Company}&taxYear={year}", Ct);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Equal(2, read.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, "/api/hrm/tax-election-queue", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_17_G12_the_class_is_recorded_by_the_job_a_declaration_and_on_demand_and_the_slab_table_follows_it_and_an_admins_threshold()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var year = rig.Today.Month >= 7 ? rig.Today.Year : rig.Today.Year - 1;
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and tax_year = $2 and period_no = 1", Ct, rig.Group, year);
        var yearStart = new DateOnly(year, 7, 1);
        var (_, salariedSlab) = await TaxTestSupport.SlabAsync(_h, rig.Company, yearStart.AddYears(-1));
        var (_, otherSlab) = await TaxTestSupport.SlabAsync(_h, rig.Company, yearStart.AddYears(-1), topRate: 0.25m);
        var (_, threshold) = await TaxTestSupport.SingleAsync(_h, rig.Company, yearStart.AddYears(-1), "rate", 0.75m);
        var classTest = new
        {
            otherIncomeKinds = new[] { "test_other_income" },
            salariedClass = "test_salaried",
            otherClass = "test_other",
            thresholdTable = threshold,
            comparison = "above",
            slabTables = new[] { new { @class = "test_salaried", table = salariedSlab }, new { @class = "test_other", table = otherSlab } },
        };
        await AssignRuleAsync(rig, RuleParameters(salariedSlab, taxpayerClass: classTest));
        var hired = yearStart.AddDays(-30);
        var employment = await rig.HireAsync(hired);
        await rig.PayAsync(employment, t.Structure, hired, (t.Basic, 150_000m));
        var employee = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, employee, employment);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");

        // No class recorded: the employee is stopped with the reason, never a guessed slab table.
        var run = await rig.RunAsync(period);
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Contains("errors.hrm.pay.tax.class_missing", (await rig.SummaryAsync(run)).ToString(), StringComparison.Ordinal);

        // The daily job records the class of the current tax year with its inputs: salary 150,000 x 12 = 1,800,000, no other income: share 1, salaried.
        await using (var jobs = await rig.JobsAsync())
        {
            await jobs.QueueAsync("hrm.taxpayer_class_daily", ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        Assert.Equal("test_salaried", await _h.ScalarAsync<string>("select class_code from hrm.taxpayer_class_records where employment_id = $1 and tax_year = $2 and basis = 'year_start'", Ct, employment, year));
        Assert.Equal(1_800_000m, await _h.ScalarAsync<decimal>("select salary_income from hrm.taxpayer_class_records where employment_id = $1", Ct, employment));
        await RefusedAsync(null, "update hrm.taxpayer_class_records set class_code = 'x' where employment_id = $1", employment);

        // TEST ONLY by hand: 1,800,000 on the salaried slab: 30,000 + 15% x 600,000 = 120,000: 10,000 a month.
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(10_000m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // The employee declares other income of 1,000,000 with proof; the officer verifies it: the decision records the class again (1,800,000 / 2,800,000 = 0.6428571429,
        // not above 0.75: the other class). The next calculation takes the other slab: 30,000 + 25% x 600,000 = 180,000: 15,000.
        var path = $"/api/hrm/me/tax-declarations/{year}";
        var created = await _h.PutAsync(employee, path, new { lines = Array.Empty<object>() }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var declaration = created.Json.GetProperty("id").GetGuid();
        var proof = await UploadAsync(employee, "hrm.tax_declarations", declaration);
        var saved = await _h.PutAsync(employee, path, new { lines = new[] { new { kind = "test_other_income", declaredAmount = 1_000_000m, fileIds = new[] { proof } } } }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var line = saved.Json.GetProperty("lines")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(employee, path + "/submit", new { }, Ct)).Status);
        var decided = await _h.PostAsync(officer, $"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", new { decision = "verify", verifiedAmount = 1_000_000m }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("test_other", await _h.ScalarAsync<string>("select class_code from hrm.taxpayer_class_records where employment_id = $1 and basis = 'declaration' and declaration_id = $2", Ct, employment, declaration));
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(15_000m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // An admin lowers the threshold to 0.6 by a new table version from today (placed whole as the S1.36 and S1.54c tests do: the service takes a version only for a
        // date ahead, FR-XM-05) and payroll evaluates on demand: 0.6428571429 is above 0.6: salaried again; the next calculation is back to 10,000.
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var ahead = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new
        {
            code = threshold, kind = "rate", companyId = rig.Company, validFrom = Iso(rig.Today.AddYears(1)), description = new { en = "TEST ONLY share" },
            rows = new[] { new { seq = 1, rate = 0.6m } },
        }, Ct);
        Assert.True(ahead.Status == HttpStatusCode.Created, ahead.Body);
        await PlaceRateAsync(rig.Company, threshold, rig.Today, 0.6m);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, "/api/hrm/pay/tax/classes/evaluate", new { employmentId = employment }, Ct)).Status);
        var evaluated = await _h.PostAsync(officer, "/api/hrm/pay/tax/classes/evaluate", new { employmentId = employment }, Ct);
        Assert.True(evaluated.Status == HttpStatusCode.OK, evaluated.Body);
        Assert.Equal("test_salaried", evaluated.Json.GetProperty("items")[0].GetProperty("classCode").GetString());
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = true });
        await rig.RunJobsAsync();
        Assert.Equal(10_000m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // The class history with its inputs: three records, the latest current; amounts with the salary class only.
        var classes = await _h.GetAsync(officer, $"/api/hrm/pay/tax/classes?employmentId={employment}", Ct);
        Assert.True(classes.Status == HttpStatusCode.OK, classes.Body);
        var items = classes.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["manual", "declaration", "year_start"], items.Select(i => i.GetProperty("basis").GetString()));
        Assert.True(items[0].GetProperty("current").GetBoolean());
        Assert.Equal("0.6428571429", items[0].GetProperty("salaryShare").GetString());
        Assert.Equal("1000000.00", items[0].GetProperty("otherIncome").GetString());
        var hidden = await _h.UserAsync(Ct);
        await _h.AssignAsync(hidden, await _h.RoleAsync(Ct, ClassRead, [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        var masked = await _h.GetAsync(hidden, $"/api/hrm/pay/tax/classes?employmentId={employment}", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        Assert.Equal(JsonValueKind.Null, masked.Json.GetProperty("items")[0].GetProperty("salaryIncome").ValueKind);
    }

    private async Task RefusedAsync(string? constraint, string sql, params object?[] values)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));
        if (constraint is not null)
        {
            Assert.Equal(constraint, e.ConstraintName);
        }
    }

    /// <summary>A new version of a TEST rate table from the date, ending the version in force there (what the service does for a version it adds).</summary>
    private async Task PlaceRateAsync(Guid company, string code, DateOnly from, decimal rate)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, "update hrm.statutory_tables set valid_to = $3, row_version = row_version + 1 where code = $1 and company_id = $2 and valid_from < $3 and (valid_to is null or valid_to > $3)", Ct, code, company, from);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', 'rate', '{"en": "TEST ONLY fictional table"}'::jsonb, $4, $5, now(), $1, now(), $1)
            """, Ct, id, code, company, from, from.AddYears(1));
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_table_rows (id, table_id, seq, rate, attributes, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 1, $3, '{}'::jsonb, now(), $2, now(), $2)
            """, Ct, Guid.CreateVersion7(), id, rate);
        await tx.CommitAsync(Ct);
    }
}
