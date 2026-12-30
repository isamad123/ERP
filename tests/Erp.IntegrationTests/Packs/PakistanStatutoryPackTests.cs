using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Packs;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// The Pakistan statutory draft as pack data (slice S1.54 part a, <c>packs/country-pk</c> 1.1.0; FR-HRM-PAY-17, -18, -19, -20, -21, FR-HRM-POL-04, -06, GHR-08, FR-KRN-CFG-02),
/// loaded from the filled reviewer form (<c>docs/handoff/2026-12-02-pakistan-reviewer-form-filled.xlsx</c>), which the product owner ruled final for this build (R-460).
/// The worked examples are computed by hand from the form's own figures and cite their cell; they test the mechanism, not the law. Nothing is hard coded: an
/// admin-role user changes a table and a policy through the existing API and the next run uses them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PakistanStatutoryPackTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Packs = "/api/cfg/packs";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    /// <summary>The company date (Asia/Karachi on the harness clock): the policy writer compares an activation date with it, not with the UTC date.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Regions = ["PB", "SD", "KP", "BA", "ICT"];
    private static readonly string[] Permanent = ["permanent"];

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    private static string Folder => Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "packs", "country-pk");

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await KeyAsync(fx);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static IEnumerable<(string File, JsonElement Root)> Objects(string type) =>
        Directory.EnumerateFiles(Path.Combine(Folder, "objects", type), "*.json").OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => (f, JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()));

    private static IEnumerable<(string Code, DateOnly From, JsonElement Value)> Tables() =>
        Objects("statutory_table").Select(o =>
        {
            var key = o.Root.GetProperty("key").GetString()!;
            var slash = key.IndexOf('/', StringComparison.Ordinal);
            return (key[..slash], DateOnly.ParseExact(key[(slash + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture), o.Root.GetProperty("value"));
        });

    private static SnapshotTable Snapshot(string code, DateOnly from)
    {
        var (_, _, value) = Tables().Single(t => t.Code == code && t.From == from);
        decimal? Num(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
        var rows = value.GetProperty("rows").EnumerateArray()
            .Select(r => new SnapshotTableRow(r.GetProperty("seq").GetInt32(), Num(r, "lowerBound"), Num(r, "upperBound"), Num(r, "fixedAmount"), Num(r, "rate"), r.TryGetProperty("key", out var k) ? k.GetString() : null))
            .ToList();
        return new SnapshotTable(code, Guid.Empty, from, value.GetProperty("kind").GetString()!, rows);
    }

    private static decimal Tax(string code, DateOnly from, decimal income)
    {
        var (v, text, problem) = StatutoryTableValues.At(Snapshot(code, from), income, StatutoryTableValues.Slab);
        Assert.True(problem is null, text);
        return v!.Value;
    }

    // ------------------------------------------------------------------ the content: every object is sourced, nothing is hidden

    [Fact]
    public void FR_HRM_PAY_21_every_statutory_object_names_its_form_cell_says_verify_and_every_UNSURE_value_says_confirm()
    {
        var all = Objects("statutory_table").Concat(Objects("policy")).ToList();
        Assert.Equal(53, all.Count); // 20 table versions and 8 policies (S1.54a); 14 table versions and 5 piece-rate gratuity templates the S1.54c mechanisms take; 4 table versions and 2 fund templates of S1.54d (sheets 13 and 3)
        foreach (var (file, root) in all)
        {
            var source = root.GetProperty("source").GetString()!;
            Assert.Contains("pakistan-reviewer-form-filled.xlsx", source, StringComparison.Ordinal);
            Assert.Contains("sheet '", source, StringComparison.Ordinal); // the cell or rows it was loaded from
            Assert.Equal("verify before go-live", root.GetProperty("verify").GetString());
            Assert.True(root.GetProperty("value").ValueKind == JsonValueKind.Object, file);
        }

        // Cells the form marks UNSURE carry the word "confirm" in what an admin sees: a table version's description, a policy's name.
        string Shown(JsonElement root) => root.GetProperty("type").GetString() == "policy" ? root.GetProperty("value").GetProperty("name").GetProperty("en").GetString()! : root.GetProperty("value").GetProperty("description").GetProperty("en").GetString()!;
        string[] unsure = ["pk.eobi_base", "pk.eobi_base_provincial", "pk.pss_wage_ceiling", "pk.pss_employer_rate", "pk.pss_max_contribution", "pk.minimum_wage", "pk.pf_exempt_rate", "pk.pf_exempt_cap", "pk.medical_exempt_rate", "pk.gratuity_exempt_cap", "pk.wwf_rate", "pk.wwf_threshold", "pk.salaried_share"];
        foreach (var (file, root) in all)
        {
            var key = root.GetProperty("key").GetString()!;
            if (unsure.Any(u => key.StartsWith(u + "/", StringComparison.Ordinal)) || key.StartsWith("gratuity:", StringComparison.Ordinal) || key.StartsWith("company_fund:", StringComparison.Ordinal) || key is "contribution_scheme:pk_eobi" or "contribution_scheme:pk_provincial_ss" or "tax_rule:pk_salaried")
            {
                Assert.Contains("onfirm", Shown(root), StringComparison.Ordinal);
            }

            if (root.GetProperty("type").GetString() == "statutory_table")
            {
                Assert.True(Shown(root).Length <= 200, file); // the pack's own limit on a description
            }
        }

        // Every amount the pack carries is in rupees, which the engine checks against the company's currency.
        foreach (var t in Tables().Where(t => t.Value.GetProperty("kind").GetString() is "slab" or "ceiling" or "lookup"))
        {
            Assert.All(t.Value.GetProperty("rows").EnumerateArray().Where(r => r.TryGetProperty("fixedAmount", out _)), r => Assert.Equal("PKR", r.GetProperty("currencyCode").GetString()));
        }

        // No cell left empty by the form is filled: Islamabad has no social security row and no EOBI alternative; no donation, pension or housing credit (no mechanism or no value).
        // S1.54c loads the cells its mechanisms take: the education credit (sheet 4 row 6), the medical allowance, employer PF and gratuity exemptions (sheet 4 rows 10 and 11,
        // sheet 5 row 9; the gratuity kind is in the month), the provident-fund periods of every gratuity template (sheet 8 B5) and the piece-rate templates (sheet 8 B9).
        foreach (var t in Tables().Where(t => t.Code.StartsWith("pk.pss_", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(t.Value.GetProperty("rows").EnumerateArray(), r => r.GetProperty("key").GetString() == "ICT");
        }

        var tax = Objects("policy").Single(o => o.Root.GetProperty("key").GetString() == "tax_rule:pk_salaried").Root.GetProperty("value").GetProperty("parameters");
        Assert.Equal(["zakat", "education"], tax.GetProperty("credits").EnumerateArray().Select(c => c.GetProperty("kind").GetString()!).ToArray());
        var education = TaxRulePolicy.Read(tax).Credits.Single(c => c.Kind == "education");
        Assert.True(education.NeedsUnits);
        Assert.Equal(("pk.education_income_limit", "below"), (education.IncomeLimit!.Table, education.IncomeLimit.Comparison));
        Assert.Equal("in_month", tax.GetProperty("irregularPayments").GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "gratuity").GetProperty("treatment").GetString());
        Assert.Equal(["medical_allowance", "employer_pf", "gratuity"], TaxRulePolicy.Read(tax).Exemptions!.Select(e => e.Code).ToArray());
        foreach (var (file, root) in Objects("policy").Where(o => o.Root.GetProperty("key").GetString()!.StartsWith("gratuity:", StringComparison.Ordinal)))
        {
            var rule = GratuityPolicy.Read(root.GetProperty("value").GetProperty("parameters"));
            Assert.True(rule.Service!.ExcludeFundPeriods!.Purposes.SequenceEqual(["provident_fund"]), file);
            Assert.Equal(root.GetProperty("key").GetString()!.EndsWith("_piece_rate", StringComparison.Ordinal) ? GratuityPolicy.HighestOfLastN : GratuityPolicy.Compensation, rule.Wage!.Source);
        }

        // The worked examples of the new cells, by hand from the form (TEST arithmetic of the mechanism, not of the law): education, 1,200,000 a year, fee 2,000,000,
        // two children: least of 5% x 2,000,000 = 100,000, 25% x 1,200,000 = 300,000, 60,000 x 2 = 120,000: 100,000 (sheet 4 row 6); medical 10% of a basic of 1,080,000
        // = 108,000 (row 10); PF least of 150,000 and 10% x 1,800,000 = 180,000: 150,000 (row 11); gratuity of 200,000 least of 75,000 and 50%: 75,000 (sheet 5 row 9).
        var y27 = new DateOnly(2026, 7, 1);
        decimal One(string code, string field) => Tables().Single(t => t.Code == code && t.From == y27).Value.GetProperty("rows")[0].GetProperty(field).GetDecimal();
        Assert.Equal(100_000m, new[] { One("pk.education_fee_rate", "rate") * 2_000_000m, One("pk.education_income_rate", "rate") * 1_200_000m, One("pk.education_per_child", "fixedAmount") * 2 }.Min());
        Assert.Equal(108_000m, One("pk.medical_exempt_rate", "rate") * 1_080_000m);
        Assert.Equal(150_000m, Math.Min(One("pk.pf_exempt_cap", "fixedAmount"), One("pk.pf_exempt_rate", "rate") * 1_800_000m));
        Assert.Equal(75_000m, Math.Min(One("pk.gratuity_exempt_cap", "fixedAmount"), One("pk.gratuity_exempt_share", "rate") * 200_000m));
        Assert.Equal(1_500_000m, One("pk.education_income_limit", "fixedAmount"));
        Assert.False(tax.GetProperty("refundsInMonth").GetBoolean()); // sheet 11 row 5: no refunds through payroll
        Assert.False(tax.GetProperty("refundAtTrueUp").GetBoolean());

        // S1.54d (sheet 13): the two fund templates, no employee deduction anywhere; WPPF's eligible workers and distribution are UNSURE in the form (row 11), so not loaded.
        // Worked examples by hand from the form: WWF 2% of a total income of 10,000,000 = 200,000; 400,000 is below the federal threshold of 500,000 (row 7): nil;
        // WPPF 5% of a net profit of 10,000,000 = 500,000 (row 8). The salaried share of sheet 3 column B is 75%. The tax rule does not test the class (no slab table for the other class).
        var y26 = new DateOnly(2025, 7, 1);
        CompanyFundPolicy Fund(string key) => CompanyFundRules.Read(Objects("policy").Single(o => o.Root.GetProperty("key").GetString() == key).Root.GetProperty("value").GetProperty("parameters"));
        CompanyFundOutcome Work(CompanyFundPolicy f, string code, decimal amount) =>
            CompanyFundRules.Calculate(f, code, amount, f.TableCodes().ToDictionary(t => t, t => Snapshot(t, y26), StringComparer.Ordinal), []);
        var wwf = Fund("company_fund:pk_wwf");
        var wppf = Fund("company_fund:pk_wppf");
        Assert.Equal(["total_income"], wwf.BaseKinds);
        Assert.Null(wppf.Workers);
        Assert.Null(wppf.Distribution);
        Assert.Null(wwf.AllocationTable); // the split between provinces is disputed (row 9): an admin adds it
        Assert.Equal(200_000m, Work(wwf, "pk_wwf", 10_000_000m).Liability);
        Assert.Equal(0m, Work(wwf, "pk_wwf", 400_000m).Liability ?? 0m);
        Assert.Equal(500_000m, Work(wppf, "pk_wppf", 10_000_000m).Liability);
        Assert.Equal(0.75m, Snapshot("pk.salaried_share", y26).Rows.Single().Rate);
        Assert.Null(TaxRulePolicy.Read(tax).TaxpayerClass);
    }

    [Fact]
    public void FR_HRM_PAY_17_the_pack_names_only_tables_that_exist_and_the_rules_name_the_pack_tables()
    {
        var codes = Tables().Select(t => t.Code).ToHashSet(StringComparer.Ordinal);
        foreach (var (_, root) in Objects("policy"))
        {
            foreach (var table in TableNames(root.GetProperty("value").GetProperty("parameters")))
            {
                Assert.Contains(table, codes);
            }
        }

        // Every table code has a version in force from the start of each tax year the form covers (2025-26 and 2026-27), except those the form gives for one year only.
        foreach (var code in new[] { "pk.salary_slabs", "pk.surcharge_rate", "pk.surcharge_threshold", "pk.eobi_base", "pk.eobi_employee_rate", "pk.eobi_employer_rate", "pk.pss_wage_ceiling", "pk.pss_employer_rate", "pk.pss_max_contribution" })
        {
            Assert.Equal([new DateOnly(2025, 7, 1), new DateOnly(2026, 7, 1)], Tables().Where(t => t.Code == code).Select(t => t.From).OrderBy(d => d).ToArray());
        }
    }

    private static IEnumerable<string> TableNames(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name is "slabTable" or "rateTable" or "thresholdTable" or "table" && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.StartsWith("pk.", StringComparison.Ordinal))
                {
                    yield return p.Value.GetString()!;
                }
                else if (p.Name == "limitTable" && p.Value.ValueKind == JsonValueKind.String)
                {
                    yield return p.Value.GetString()!;
                }

                foreach (var inner in TableNames(p.Value))
                {
                    yield return inner;
                }
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                foreach (var inner in TableNames(item))
                {
                    yield return inner;
                }
            }
        }
    }

    // ------------------------------------------------------------------ slab continuity and worked examples (by hand from the form)

    [Fact]
    public void FR_HRM_PAY_17_FR_HRM_PAY_21_slab_continuity_tax_at_each_upper_bound_equals_the_next_fixed_amount_for_both_years()
    {
        foreach (var (code, from, value) in Tables().Where(t => t.Code == "pk.salary_slabs"))
        {
            var rows = value.GetProperty("rows").EnumerateArray().OrderBy(r => r.GetProperty("seq").GetInt32()).ToList();
            Assert.Equal(from.Year == 2025 ? 6 : 8, rows.Count); // sheet 3 rows 13-18 and 5-12
            Assert.Equal(0m, rows[0].GetProperty("lowerBound").GetDecimal());
            Assert.False(rows[^1].TryGetProperty("upperBound", out _)); // the top slab is open
            for (var i = 0; i < rows.Count - 1; i++)
            {
                var upper = rows[i].GetProperty("upperBound").GetDecimal();
                Assert.Equal(upper, rows[i + 1].GetProperty("lowerBound").GetDecimal()); // no gap, no overlap
                var atUpper = rows[i].GetProperty("fixedAmount").GetDecimal() + (rows[i].GetProperty("rate").GetDecimal() * (upper - rows[i].GetProperty("lowerBound").GetDecimal()));
                Assert.Equal(rows[i + 1].GetProperty("fixedAmount").GetDecimal(), atUpper); // the form's check row, sheet 3 B19
                Assert.Equal(atUpper, Tax(code, from, upper)); // and the engine's own reader agrees at the bound
            }
        }
    }

    [Fact]
    public void FR_HRM_PAY_17_worked_examples_by_hand_from_the_forms_slabs_surcharge_eobi_and_provincial_social_security()
    {
        var y26 = new DateOnly(2025, 7, 1);
        var y27 = new DateOnly(2026, 7, 1);

        // 2026-27 (sheet 3 rows 5-12): 1,000,000 is in slab 2: 0 + 1% x (1,000,000 - 600,000) = 4,000.
        Assert.Equal(4_000m, Tax("pk.salary_slabs", y27, 1_000_000m));
        // 3,000,000 is in slab 4: 116,000 + 20% x 800,000 = 276,000 (23,000 a month).
        Assert.Equal(276_000m, Tax("pk.salary_slabs", y27, 3_000_000m));
        // 12,000,000 is in the open slab 8: 1,424,000 + 35% x 5,000,000 = 3,174,000.
        Assert.Equal(3_174_000m, Tax("pk.salary_slabs", y27, 12_000_000m));
        // 2025-26 (sheet 3 rows 13-18): 3,000,000 is in slab 4: 116,000 + 23% x 800,000 = 300,000; 5,000,000 in slab 6: 616,000 + 35% x 900,000 = 931,000.
        Assert.Equal(300_000m, Tax("pk.salary_slabs", y26, 3_000_000m));
        Assert.Equal(931_000m, Tax("pk.salary_slabs", y26, 5_000_000m));

        // Surcharge (sheet 5 rows 5-6): 2025-26 on 12,000,000: tax 616,000 + 35% x 7,900,000 = 3,381,000, 9% of it = 304,290; 2026-27 the rate is nil.
        Assert.Equal(3_381_000m, Tax("pk.salary_slabs", y26, 12_000_000m));
        var rate26 = Snapshot("pk.surcharge_rate", y26).Rows.Single().Rate!.Value;
        var rate27 = Snapshot("pk.surcharge_rate", y27).Rows.Single().Rate!.Value;
        Assert.Equal(304_290m, 3_381_000m * rate26);
        Assert.Equal(0m, 3_174_000m * rate27);
        Assert.Equal(10_000_000m, Snapshot("pk.surcharge_threshold", y27).Rows.Single().FixedAmount);

        // EOBI (sheet 6 rows 5-6): base 40,700 from 2026-07-01, employee 1% = 407, employer 5% = 2,035 (sheet 0 row 37 and rows 30-35 use the same base).
        var eobiBase = ContributionTables.At(Snapshot("pk.eobi_base", y27), null, false).Value!.Value;
        Assert.Equal(40_700m, eobiBase);
        Assert.Equal(407m, eobiBase * Snapshot("pk.eobi_employee_rate", y27).Rows.Single().Rate!.Value);
        Assert.Equal(2_035m, eobiBase * Snapshot("pk.eobi_employer_rate", y27).Rows.Single().Rate!.Value);
        Assert.Equal(37_000m, ContributionTables.At(Snapshot("pk.eobi_base", y26), null, false).Value!.Value); // the previous year, for backdated corrections

        // Provincial social security (sheet 7): employer 6% of the ceiling by region: Sindh 43,000 x 6% = 2,580 (its own maximum), KP 45,000 x 6% = 2,700, Punjab 40,000 x 6% = 2,400.
        foreach (var (region, ceiling, share) in new[] { ("SD", 43_000m, 2_580m), ("KP", 45_000m, 2_700m), ("PB", 40_000m, 2_400m), ("BA", 40_000m, 2_400m) })
        {
            var c = ContributionTables.At(Snapshot("pk.pss_wage_ceiling", y27), region, false).Value!.Value;
            var r = ContributionTables.At(Snapshot("pk.pss_employer_rate", y27), region, true).Value!.Value;
            var m = ContributionTables.At(Snapshot("pk.pss_max_contribution", y27), region, false).Value!.Value;
            Assert.Equal(ceiling, c);
            Assert.Equal(share, c * r);
            Assert.Equal(m, c * r); // the form's maximum equals the rate on the ceiling in every row
        }

        // Balochistan has no 2025-26 row (the form's row starts 2026-07-01) and Islamabad none: the mechanism says so rather than guessing.
        Assert.NotNull(ContributionTables.At(Snapshot("pk.pss_wage_ceiling", y26), "BA", false).Problem);
        Assert.NotNull(ContributionTables.At(Snapshot("pk.pss_wage_ceiling", y27), "ICT", false).Problem);

        // Minimum wages 2026-27 (sheet 0 rows 30-34).
        Assert.Equal([40_000m, 43_000m, 45_000m, 40_000m, 40_700m], Regions.Select(k => ContributionTables.At(Snapshot("pk.minimum_wage", y27), k, false).Value!.Value).ToArray());
    }

    // ------------------------------------------------------------------ install, impact preview, upgrade keeps an override

    private static void CopyDirectory(string from, string to, Func<string, bool>? skip = null)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("manifest.json", StringComparison.Ordinal)))
        {
            var relative = Path.GetRelativePath(from, file);
            if (skip?.Invoke(relative) == true)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, relative))!);
            File.Copy(file, Path.Combine(to, relative), true);
        }
    }

    private async Task PublishVariantAsync(string id, string version, Func<string, bool>? skip = null, Action<string>? edit = null)
    {
        var copy = fx.TempFile($"pk-{id}-{version}");
        CopyDirectory(Folder, copy, skip);
        var pack = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(copy, "pack.json")))!;
        pack["id"] = id;
        pack["version"] = version;
        File.WriteAllText(Path.Combine(copy, "pack.json"), pack.ToJsonString());
        edit?.Invoke(copy);
        await PackCatalog.PublishAsync(fx.Options.ConnectionString, fx.Admin, await SignedAsync(fx, copy), fx.Clock, Ct);
    }

    private async Task<(string Code, Guid Admin)> CustomerAsync()
    {
        var code = await _h.ProvisionAsync("ps" + Guid.NewGuid().ToString("N")[..4], Ct);
        return (code, await _h.UserAsync(Ct, code, "tenant_admin"));
    }

    /// <summary>A change that waits for a second person (the customer's own approval settings) is approved by the other administrator; one that went through is left.</summary>
    private async Task SettleAsync(Answer answer, Guid approver, string code)
    {
        if (answer.Status == HttpStatusCode.Accepted || answer.Json.TryGetProperty("requestId", out _))
        {
            var done = await _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{answer.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct, code);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
            return;
        }

        Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Created, answer.Body);
    }

    private async Task<T> ScalarAsync<T>(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<T>(c, sql, Ct, values);
    }

    [Fact]
    public async Task FR_HRM_POL_04_FR_HRM_PAY_21_FR_KRN_CFG_02_the_pack_installs_on_a_fresh_customer_with_its_tables_and_policies_and_assigns_nothing()
    {
        var id = NewId("pk");
        await PublishVariantAsync(id, "1.1.0");
        var (code, admin) = await CustomerAsync();
        var installed = await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, code);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);
        var companies = await ScalarAsync<long>(code, "select count(*) from org.companies where not is_deleted and btrim(country_code) = 'PK'");
        Assert.True(companies >= 1);
        var added = installed.Json.GetProperty("result").GetProperty("added").GetInt64();
        var allObjects = Directory.EnumerateFiles(Path.Combine(Folder, "objects"), "*.json", SearchOption.AllDirectories).Count();
        Assert.Equal(allObjects - Objects("policy").Count() + (Objects("policy").Count() * companies), added); // a policy is made for every company of the pack's country

        // Tenant-wide table versions with all their rows; the 2026 version of each table ends the 2025 one at its start.
        Assert.Equal(38L, await ScalarAsync<long>(code, "select count(*) from hrm.statutory_tables where source = 'pack' and company_id is null and code like 'pk.%'")); // 20 of S1.54a, 14 of S1.54c, 4 of S1.54d
        var rows = Tables().Sum(t => t.Value.GetProperty("rows").GetArrayLength());
        Assert.Equal((long)rows, await ScalarAsync<long>(code, "select count(*) from hrm.statutory_table_rows r join hrm.statutory_tables t on t.id = r.table_id where t.source = 'pack' and t.code like 'pk.%'"));
        Assert.Equal(new DateOnly(2026, 7, 1), await ScalarAsync<DateOnly>(code, "select valid_to from hrm.statutory_tables where code = 'pk.salary_slabs' and valid_from = '2025-07-01'"));
        Assert.True(await ScalarAsync<bool>(code, "select valid_to is null from hrm.statutory_tables where code = 'pk.salary_slabs' and valid_from = '2026-07-01'")); // the newest version stays open ended

        // Fifteen policies per company: one tax rule, two contribution schemes, five gratuity templates, five piece-rate gratuity templates (S1.54c) and two fund templates (S1.54d); each has its first version in force and none is assigned to anybody (it is off until an admin assigns it).
        Assert.Equal(15 * companies, await ScalarAsync<long>(code, "select count(*) from hrm.policies where source = 'pack' and policy_type in ('tax_rule', 'contribution_scheme', 'gratuity', 'company_fund')"));
        Assert.Equal(0L, await ScalarAsync<long>(code, "select count(*) from hrm.policy_assignments a join hrm.policies p on p.id = a.policy_id where p.source = 'pack' and p.policy_type in ('tax_rule', 'contribution_scheme', 'gratuity', 'company_fund')"));
        Assert.Equal(0L, await ScalarAsync<long>(code, "select count(*) from hrm.compliance_obligations")); // no pack object type carries an obligation (recorded for the product owner)
        Assert.Equal(Objects("policy").Count(), (int)await ScalarAsync<long>(code, "select count(distinct code) from hrm.policies where source = 'pack' and policy_type in ('tax_rule', 'contribution_scheme', 'gratuity', 'company_fund')"));

        // A second install is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, code)).Status);
    }

    [Fact]
    public async Task FR_HRM_POL_06_FR_HRM_PAY_21_GHR_08_a_staged_release_shows_its_impact_and_the_upgrade_keeps_the_customers_policy_version_and_table_version()
    {
        var id = NewId("pk");
        // What customers have today: the first content only (no statutory object); then the statutory draft is staged as the next release.
        await PublishVariantAsync(id, "1.0.0", skip: r => r.StartsWith("objects" + Path.DirectorySeparatorChar + "statutory_table", StringComparison.Ordinal) || r.StartsWith("objects" + Path.DirectorySeparatorChar + "policy", StringComparison.Ordinal));
        var (code, admin) = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, code)).Status);
        await PublishVariantAsync(id, "1.1.0");
        var companies = await ScalarAsync<long>(code, "select count(*) from org.companies where not is_deleted and btrim(country_code) = 'PK'");

        // The impact preview names everything the upgrade would add, and writes nothing.
        var tablesImpact = await _h.GetAsync(admin, $"{Packs}/{id}/impact?objectType=statutory_table", Ct, code);
        Assert.True(tablesImpact.Status == HttpStatusCode.OK, tablesImpact.Body);
        Assert.Equal("1.0.0", tablesImpact.Json.GetProperty("fromVersion").GetString());
        Assert.Equal("1.1.0", tablesImpact.Json.GetProperty("toVersion").GetString());
        Assert.Equal(38, tablesImpact.Json.GetProperty("total").GetInt32());
        Assert.All(tablesImpact.Json.GetProperty("items").EnumerateArray(), i => Assert.Equal("add", i.GetProperty("effect").GetString()));
        var policiesImpact = await _h.GetAsync(admin, $"{Packs}/{id}/impact?objectType=policy", Ct, code);
        Assert.Equal(15 * companies, policiesImpact.Json.GetProperty("total").GetInt64());
        Assert.Equal(0L, await ScalarAsync<long>(code, "select count(*) from hrm.statutory_tables where code like 'pk.%'"));

        var upgraded = await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { version = "1.1.0" }, Ct, code);
        Assert.True(upgraded.Status == HttpStatusCode.OK, upgraded.Body);
        Assert.Equal(38L, await ScalarAsync<long>(code, "select count(*) from hrm.statutory_tables where source = 'pack' and code like 'pk.%'"));

        // An admin-role user changes a policy (a new version of the KP gratuity template, rounding to 10) and a table (an own version of the slabs from 2027-07-01).
        var hr = await _h.UserAsync(Ct, code, "hr_admin");
        var policy = await ScalarAsync<Guid>(code, "select id from hrm.policies where source = 'pack' and code = 'pk_gratuity_kp' order by created_at limit 1");
        var changed = JsonNode.Parse(Objects("policy").Single(o => o.Root.GetProperty("key").GetString() == "gratuity:pk_gratuity_kp").Root.GetProperty("value").GetProperty("parameters").GetRawText())!;
        changed["rounding"]!["unit"] = 10;
        var draft = await _h.PostAsync(hr, $"/api/hrm/policies/{policy}/versions", new { parameters = changed }, Ct, code);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var activated = await _h.PostAsync(hr, $"/api/hrm/policy-versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(CompanyToday.AddDays(1)), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct, code);
        await SettleAsync(activated, await _h.UserAsync(Ct, code, "hr_admin"), code); // the second HR administrator approves
        var manager = await _h.UserAsync(Ct, code, "payroll_manager");
        var own = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new
        {
            code = "pk.salary_slabs", kind = "slab", validFrom = "2027-07-01", description = new { en = "Customer's own slabs from 2027" },
            rows = new object[] { new { seq = 1, lowerBound = 0m, upperBound = 600_000m, fixedAmount = 0m, rate = 0m }, new { seq = 2, lowerBound = 600_000m, fixedAmount = 0m, rate = 0.02m } },
        }, Ct, code);
        await SettleAsync(own, await _h.UserAsync(Ct, code, "payroll_manager"), code); // the second payroll manager approves
        var ownTable = await ScalarAsync<Guid>(code, "select id from hrm.statutory_tables where code = 'pk.salary_slabs' and source = 'tenant'");

        // 1.1.1 changes the pack's KP template (its rounding to 5) and renames it: the customer's version is kept, everything else follows the pack.
        await PublishVariantAsync(id, "1.1.1", edit: copy =>
        {
            var file = Path.Combine(copy, "objects", "policy", "gratuity__pk_gratuity_kp.json");
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            node["value"]!["parameters"]!["rounding"]!["unit"] = 5;
            File.WriteAllText(file, node.ToJsonString());
        });
        var staged = await _h.GetAsync(admin, $"{Packs}/{id}/impact?objectType=policy", Ct, code);
        Assert.Contains(staged.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == "gratuity:pk_gratuity_kp" && i.GetProperty("effect").GetString() == "keep");
        var second = await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { version = "1.1.1" }, Ct, code);
        Assert.True(second.Status == HttpStatusCode.OK, second.Body);
        Assert.True(second.Json.GetProperty("result").GetProperty("kept").GetInt32() >= 1);
        Assert.Equal(1L, await ScalarAsync<long>(code, "select count(*) from hrm.policy_versions where policy_id = $1 and parameters #>> '{rounding,unit}' = '10' and valid_to is null", policy));
        Assert.Equal(0L, await ScalarAsync<long>(code, "select count(*) from hrm.policy_versions where policy_id = $1 and parameters #>> '{rounding,unit}' = '5'", policy));
        Assert.Equal("tenant", await ScalarAsync<string>(code, "select source from hrm.statutory_tables where id = $1", ownTable));
        Assert.Equal(new DateOnly(2027, 7, 1), await ScalarAsync<DateOnly>(code, "select valid_to from hrm.statutory_tables where code = 'pk.salary_slabs' and valid_from = '2026-07-01'")); // the customer's version still ends the pack's
    }

    // ------------------------------------------------------------------ an admin changes a table and a policy; the next run uses them

    /// <summary>
    /// A table version of the company written whole in one transaction with its rows from the pack, dated in the past: the same way the S1.36 tests place a version in force,
    /// because the service refuses a version that is already in force (FR-XM-05: a correction is a new version from a later date) and a run cannot be calculated before its cut-off.
    /// </summary>
    // The harness company's currency is a fictional one, so the placed rows carry no currency (the pack's own rows are PKR, checked in the content test).
    private async Task PlaceTableAsync(Guid company, string code, DateOnly from, JsonNode rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, "update hrm.statutory_tables set valid_to = $3, row_version = row_version + 1 where code = $1 and company_id = $2 and valid_to is null and valid_from < $3", Ct, code, company, from); // the version in force ends where the new one starts (the service does this for a version it adds)
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $5, '{"en": "Pakistan draft table (S1.54a)"}'::jsonb, $4, now(), $1, now(), $1)
            """, Ct, id, code, company, from, Tables().First(t => t.Code == code).Value.GetProperty("kind").GetString()!);
        foreach (var row in rows.AsArray())
        {
            decimal? Num(string name) => row![name] is { } n ? n.GetValue<decimal>() : null;
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, currency_code, rate, key, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, row!["seq"]!.GetValue<int>(), Num("lowerBound"), Num("upperBound"), Num("fixedAmount"), null, Num("rate"), row["key"]?.GetValue<string>());
        }

        await tx.CommitAsync(Ct);
    }

    private static JsonNode PackRows(string code, DateOnly from) => JsonNode.Parse(Tables().Single(t => t.Code == code && t.From == from).Value.GetProperty("rows").GetRawText())!;

    [Fact]
    public async Task FR_HRM_PAY_17_FR_HRM_PAY_21_the_pack_rule_taxes_a_salary_by_hand_and_an_admin_edit_of_a_table_and_a_policy_is_used_by_the_next_run()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var yearStart = t.Periods[0].Start;
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");

        // The pack's 2026-27 rows (the engine reads rows and the rule, not a date), in force for the rig's tax year.
        var y27 = new DateOnly(2026, 7, 1);
        await PlaceTableAsync(rig.Company, "pk.salary_slabs", yearStart, PackRows("pk.salary_slabs", y27));
        await PlaceTableAsync(rig.Company, "pk.surcharge_rate", yearStart, PackRows("pk.surcharge_rate", y27));
        await PlaceTableAsync(rig.Company, "pk.surcharge_threshold", yearStart, PackRows("pk.surcharge_threshold", y27));

        // The pack's tax rule as written in the pack, assigned to the permanent employees of the company by HR (the pack assigns nobody).
        var rule = JsonNode.Parse(Objects("policy").Single(o => o.Root.GetProperty("key").GetString() == "tax_rule:pk_salaried").Root.GetProperty("value").GetProperty("parameters").GetRawText())!;
        var from = rig.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "tax_rule", rule, from, Ct, "pk_salaried_" + Guid.NewGuid().ToString("N")[..6]);
        var set = await _h.ActivateSetAsync(rig.Hr, rig.Company, "tax_rule", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);

        var hired = yearStart.AddDays(-30);
        var low = await rig.HireAsync(hired);
        var high = await rig.HireAsync(hired);
        await rig.PayAsync(low, t.Structure, hired, (t.Basic, 100_000m));
        await rig.PayAsync(high, t.Structure, hired, (t.Basic, 250_000m));

        // By hand from sheet 3 rows 5-12: 100,000 x 12 = 1,200,000 is the start of slab 3: 6,000 a year, 500 a month; 250,000 x 12 = 3,000,000: 116,000 + 20% x 800,000 = 276,000, 23,000 a month.
        var first = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal(500m, await TaxTestSupport.TaxOfAsync(_h, t, first, low));
        Assert.Equal(23_000m, await TaxTestSupport.TaxOfAsync(_h, t, first, high));

        // The admin edits the slab table: slab 4 at 25% from month 2 (placed as the S1.36 tests do, since the run is in the past and the service refuses a version already in force).
        var edited = PackRows("pk.salary_slabs", y27);
        edited[3]!["rate"] = 0.25m;
        await PlaceTableAsync(rig.Company, "pk.salary_slabs", t.Periods[1].Start, edited);

        // The admin-role user changes the same table through the service: a version dated ahead is accepted, one already in force is refused (a correction is a new version from a later date, FR-XM-05).
        var ahead = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new { code = "pk.salary_slabs", kind = "slab", companyId = rig.Company, validFrom = Iso(rig.Today.AddYears(1)), description = new { en = "Admin edit, slab 4 at 25%" }, rows = edited }, Ct);
        Assert.True(ahead.Status == HttpStatusCode.Created, ahead.Body);
        var behind = await _h.PostAsync(manager, "/api/hrm/pay/tax/tables", new { code = "pk.surcharge_rate", kind = "rate", companyId = rig.Company, validFrom = Iso(t.Periods[1].Start), description = new { en = "Too late" }, rows = PackRows("pk.surcharge_rate", y27) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.tax.table_month_calculated"), (behind.Status, behind.Text("title"))); // refused as it is entered (G24, R-3858)

        // The policy is edited through the API too: the table in force at the period end is read.
        var changed = JsonNode.Parse(rule.ToJsonString())!;
        changed["tableDate"] = "period_end";
        var draft = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policy}/versions", new { parameters = changed }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var activated = await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(t.Periods[1].Start), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);

        // Month 2 by hand: annual tax 116,000 + 25% x 800,000 = 316,000; 23,000 taken; (316,000 - 23,000) / 11 = 26,636.36, rounded to the rupee by the pack's rule: 26,636. The low salary is unchanged (slab 3 was not edited).
        var second = await TaxTestSupport.CalculateAsync(t, t.Periods[1]);
        Assert.Equal(26_636m, await TaxTestSupport.TaxOfAsync(_h, t, second, high));
        Assert.Equal(500m, await TaxTestSupport.TaxOfAsync(_h, t, second, low));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, second, high);
        var trace = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-results/{result}/trace", Ct);
        Assert.True(trace.Status == HttpStatusCode.OK, trace.Body);
        Assert.Contains("pk.salary_slabs", trace.Body, StringComparison.Ordinal);
        Assert.Contains("0.25", trace.Body, StringComparison.Ordinal);
    }
}
