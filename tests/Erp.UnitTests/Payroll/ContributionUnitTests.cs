using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The contribution scheme mechanism of slice S1.37a as pure rules (FR-HRM-PAY-20, -21, -02): the <c>contribution_scheme</c> parameters and their check, table values
/// by region, the base from components or a table, the ceiling, pro-rata by paid days, both shares, rounding, the limit check, applicability by registration and the
/// problems that leave an employee incomplete.
/// <para><b>Every scheme, table and number here is FICTIONAL and for tests only</b> (codes <c>test_*</c> and <c>test.*</c>, regions <c>TA</c> and <c>TB</c>); none stands
/// for any law, rate, base or ceiling (AS-4, R-002, R-239).</para>
/// </summary>
public sealed class ContributionUnitTests
{
    private static readonly DateOnly From = new(2027, 7, 1);
    private static readonly string[] BaseFlag = ["test_base"];
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] Unknown = ["x"];

    private static SnapshotTable Amount(string code, decimal value, string kind = "lookup") =>
        new(code, Guid.CreateVersion7(), From, kind, [new SnapshotTableRow(1, null, null, value, null, null)]);

    private static SnapshotTable Rate(string code, decimal value) =>
        new(code, Guid.CreateVersion7(), From, "rate", [new SnapshotTableRow(1, null, null, null, value, null)]);

    private static SnapshotTable RateByRegion(string code, params (string Region, decimal Rate)[] rows) =>
        new(code, Guid.CreateVersion7(), From, "rate", [.. rows.Select((r, i) => new SnapshotTableRow(i + 1, null, null, null, r.Rate, r.Region))]);

    /// <summary>TEST ONLY: a fixed-base scheme (base 30,000 from a table, ceiling 25,000), employee 1%, employer 5%, rounded to 1 half up.</summary>
    private static ContributionScheme FixedScheme(string proRata = "none", string? limit = null) => new(
        "statutory", false,
        new ContributionBase("table", [], [], "test.fixed_base", proRata),
        new ContributionCeiling("table", "test.ceiling", proRata),
        new ContributionShare("rate", "test.ee_rate", "TEST_EE", limit),
        new ContributionShare("rate", "test.er_rate", "TEST_ER", null),
        1m, "half_up", true);

    private static IReadOnlyList<SnapshotTable> FixedTables() =>
        [Amount("test.fixed_base", 30_000m), Amount("test.ceiling", 25_000m, "ceiling"), Rate("test.ee_rate", 0.01m), Rate("test.er_rate", 0.05m)];

    /// <summary>TEST ONLY: a provincial scheme on components flagged test_base, employer share only, rate 6% in region TA and 7% in TB, rounded to 1 half up.</summary>
    private static ContributionScheme ProvincialScheme(string? ceiling = null) => new(
        "statutory", true,
        new ContributionBase("components", BaseFlag, ["test_excluded"], null, null),
        ceiling is null ? new ContributionCeiling("none", null, null) : new ContributionCeiling("table", ceiling, "none"),
        new ContributionShare("none", null, null, null),
        new ContributionShare("rate", "test.prov_rate", "TEST_PROV_ER", null),
        1m, "half_up", false);

    private static ContributionFrozen Frozen(string? region, params ContributionFrozenScheme[] schemes) => new(new DateOnly(2027, 7, 31), Guid.CreateVersion7(), region, schemes);

    private static ContributionFrozenScheme Applicable(string code, ContributionScheme scheme, IReadOnlyList<SnapshotTable> tables) =>
        new(code, Guid.CreateVersion7(), scheme, ContributionFrozenScheme.Applicable, null, tables, null, null);

    private static StatutoryComponent Component(string code, string kind) =>
        new(Guid.CreateVersion7(), code, kind, Guid.CreateVersion7(), new Dictionary<string, bool> { ["statutory"] = true, ["contribution"] = true }, null);

    private static StatutoryLine Line(string code, string kind, decimal amount, params string[] flags) =>
        new(Guid.CreateVersion7(), code, kind, amount, flags.ToDictionary(f => f, _ => true));

    private static readonly Dictionary<string, decimal> FullMonth = new() { [PayInputNames.PaidDays] = 31m, [PayInputNames.PeriodDays] = 31m };

    private static ContributionOutcome Calc(ContributionFrozen frozen, string code, string kind, IReadOnlyList<StatutoryLine>? lines = null, IReadOnlyDictionary<string, decimal>? inputs = null)
    {
        var outcome = ContributionCalculation.Calculate(frozen, Component(code, kind), lines ?? [], inputs ?? FullMonth);
        return outcome;
    }

    [Fact]
    public void FR_HRM_PAY_20_a_fixed_base_scheme_with_a_ceiling_gives_both_shares_by_hand()
    {
        // By hand (TEST ONLY): base 30,000 capped at 25,000; employee 1% = 250; employer 5% = 1,250.
        var frozen = Frozen(null, Applicable("test_eobi", FixedScheme(), FixedTables()));
        var employee = Calc(frozen, "TEST_EE", "deduction");
        var employer = Calc(frozen, "TEST_ER", "employer_contribution");
        Assert.True(employee.Problem is null, string.Join("\n", employee.Steps));
        Assert.Equal((250m, 25_000m, 0.01m, "test_eobi", "employee"), (employee.Amount, employee.Base, employee.Rate, employee.Scheme, employee.Share));
        Assert.Equal((1_250m, 25_000m, 0.05m, "employer"), (employer.Amount, employer.Base, employer.Rate, employer.Share));
        Assert.Contains(employee.Steps, s => s.StartsWith("test.fixed_base (version ", StringComparison.Ordinal) && s.EndsWith("fixed amount 30000", StringComparison.Ordinal));
        Assert.Contains(employee.Steps, s => s == "base 30000 above the ceiling 25000: 25000");
        Assert.Contains(employee.Steps, s => s.StartsWith("scheme test_eobi (policy version ", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_06_R_430_an_arrears_line_in_a_component_base_makes_the_employee_incomplete_until_the_professional_says_how_arrears_count()
    {
        // S1.39a (AS-4): whether arrears count in the base of the month paid, the month earned or not at all is statutory. TEST ONLY scheme and tables.
        var tables = new[] { RateByRegion("test.prov_rate", ("TA", 0.06m)) };
        var frozen = Frozen("TA", Applicable("test_pessi", ProvincialScheme(), tables));
        IReadOnlyList<StatutoryLine> own = [Line("BASIC", "earning", 40_000m, "test_base")];
        Assert.Equal(2_400m, Calc(frozen, "TEST_PROV_ER", "employer_contribution", own).Amount);
        IReadOnlyList<StatutoryLine> withArrears = [.. own, Line("BASIC", "earning", 10_000m, "test_base") with { PeriodStart = new DateOnly(2027, 4, 1) }];
        var refused = Calc(frozen, "TEST_PROV_ER", "employer_contribution", withArrears);
        Assert.Equal((ContributionCalculation.ArrearsInBase, (decimal?)null), (refused.Problem, refused.Amount));
        Assert.Contains(refused.Steps, s => s.Contains("arrears of the period from 2027-04-01", StringComparison.Ordinal));

        // An arrears line outside the scheme's base (no flag of it) changes nothing.
        IReadOnlyList<StatutoryLine> outside = [.. own, Line("ALLOW", "earning", 3_000m) with { PeriodStart = new DateOnly(2027, 4, 1) }];
        Assert.Equal(2_400m, Calc(frozen, "TEST_PROV_ER", "employer_contribution", outside).Amount);
    }

    [Fact]
    public void G7_FR_HRM_PAY_20_R_3767_a_scheme_that_says_how_arrears_count_is_calculated_and_one_that_does_not_reads_and_writes_as_before()
    {
        // TEST ONLY scheme: 6% of 40,000, and of 10,000 arrears of an earlier month under a ceiling of 45,000.
        var tables = new[] { RateByRegion("test.prov_rate", ("TA", 0.06m)), Amount("test.ceiling", 45_000m, "ceiling") };
        ContributionFrozen With(string? word) => Frozen("TA", Applicable("test_pessi", ProvincialScheme("test.ceiling") with { Arrears = word }, tables));
        IReadOnlyList<StatutoryLine> Lines(decimal arrears) => [Line("BASIC", "earning", 40_000m, "test_base"), Line("BASIC", "earning", arrears, "test_base") with { PeriodStart = new DateOnly(2027, 4, 1) }];
        ContributionOutcome Of(string? word, decimal arrears) => Calc(With(word), "TEST_PROV_ER", "employer_contribution", Lines(arrears));

        Assert.Equal((2_700m, 45_000m), (Of("this_month", 10_000m).Amount, Of("this_month", 10_000m).Base)); // in the month it is paid, under that month's ceiling
        Assert.Equal((2_400m, 40_000m), (Of("not_counted", 10_000m).Amount, Of("not_counted", 10_000m).Base));
        Assert.Equal((2_100m, 35_000m), (Of("this_month", -5_000m).Amount, Of("this_month", -5_000m).Base)); // too much was paid before: it counts the other way
        Assert.True(Of("this_month", -50_000m).Amount is 0m, "a base is never below zero");
        Assert.Contains(Of("not_counted", 10_000m).Steps, s => s.Contains("2027-04-01", StringComparison.Ordinal)); // the reader sees what was left out

        // Without the word: not calculated, and nothing of it in a stored snapshot.
        Assert.Equal(ContributionCalculation.ArrearsInBase, Of(null, 10_000m).Problem);
        Assert.DoesNotContain("arrears", JsonSerializer.Serialize(With(null), JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"arrears\":\"this_month\"", JsonSerializer.Serialize(With("this_month"), JsonSerializerOptions.Web), StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_PAY_15_R_446_an_off_cycle_payment_in_a_component_base_stops_the_employee_and_a_base_it_does_not_reach_gives_nothing()
    {
        // S1.39b (AS-4): how a bonus or other off-cycle payment counts against the month's base and ceiling is statutory. TEST ONLY scheme and tables.
        var tables = new[] { RateByRegion("test.prov_rate", ("TA", 0.06m)) };
        var frozen = Frozen("TA", Applicable("test_pessi", ProvincialScheme(), tables));
        IReadOnlyList<StatutoryLine> bonus = [Line("BONUS", "earning", 50_000m, "test_base")];
        var refused = ContributionCalculation.Calculate(frozen, Component("TEST_PROV_ER", "employer_contribution"), bonus, FullMonth, offCycle: true);
        Assert.Equal((ContributionCalculation.OffCycleBase, (decimal?)null), (refused.Problem, refused.Amount));
        // A payment outside the base (no flag of it) gives a zero share in the off-cycle run; the regular run takes the month's share as before (6% of 50,000 = 3,000).
        IReadOnlyList<StatutoryLine> outside = [Line("BONUS", "earning", 50_000m)];
        Assert.Equal(0m, ContributionCalculation.Calculate(frozen, Component("TEST_PROV_ER", "employer_contribution"), outside, FullMonth, offCycle: true).Amount);
        Assert.Equal(3_000m, Calc(frozen, "TEST_PROV_ER", "employer_contribution", bonus).Amount);
        // A base from a table is the period's: an off-cycle run never takes it again (zero), the regular run does (TEST ONLY 1% of the capped 25,000 = 250).
        var fixedFrozen = Frozen(null, Applicable("test_eobi", FixedScheme(), FixedTables()));
        Assert.Equal(0m, ContributionCalculation.Calculate(fixedFrozen, Component("TEST_EE", "deduction"), bonus, FullMonth, offCycle: true).Amount);
        Assert.Equal(250m, Calc(fixedFrozen, "TEST_EE", "deduction").Amount);
    }

    [Fact]
    public void FR_HRM_PAY_20_a_fixed_base_is_pro_rata_by_paid_days_only_when_the_scheme_says_so()
    {
        // By hand (TEST ONLY): 15 paid days of 30: base 30,000 x 15 / 30 = 15,000, ceiling 25,000 x 15 / 30 = 12,500; employee 1% = 125.
        var half = new Dictionary<string, decimal> { [PayInputNames.PaidDays] = 15m, [PayInputNames.PeriodDays] = 30m };
        var prorated = Calc(Frozen(null, Applicable("test_eobi", FixedScheme("paid_days"), FixedTables())), "TEST_EE", "deduction", inputs: half);
        Assert.Equal((125m, 12_500m), (prorated.Amount, prorated.Base));
        var whole = Calc(Frozen(null, Applicable("test_eobi", FixedScheme(), FixedTables())), "TEST_EE", "deduction", inputs: half);
        Assert.Equal((250m, 25_000m), (whole.Amount, whole.Base));
    }

    [Fact]
    public void FR_HRM_PAY_20_a_provincial_scheme_takes_the_rate_of_the_work_locations_region_on_a_base_of_flagged_components()
    {
        // By hand (TEST ONLY): BASIC 40,000 (flagged) + HOUSE 10,000 (flagged) - UNPAID 2,000 (a flagged deduction) = 48,000; ALLOW 5,000 has no flag, BONUS is excluded,
        // an employer line never counts. Region TA 6% = 2,880; region TB 7% = 3,360.
        IReadOnlyList<StatutoryLine> lines =
        [
            Line("BASIC", "earning", 40_000m, "test_base"), Line("HOUSE", "earning", 10_000m, "test_base"), Line("ALLOW", "earning", 5_000m),
            Line("BONUS", "earning", 9_000m, "test_base", "test_excluded"), Line("UNPAID", "deduction", 2_000m, "test_base"), Line("OTHER_ER", "employer_contribution", 700m, "test_base"),
        ];
        var tables = new[] { RateByRegion("test.prov_rate", ("TA", 0.06m), ("TB", 0.07m)) };
        var ta = Calc(Frozen("TA", Applicable("test_pessi", ProvincialScheme(), tables)), "TEST_PROV_ER", "employer_contribution", lines);
        var tb = Calc(Frozen("TB", Applicable("test_pessi", ProvincialScheme(), tables)), "TEST_PROV_ER", "employer_contribution", lines);
        Assert.Equal((2_880m, 48_000m, 0.06m), (ta.Amount, ta.Base, ta.Rate));
        Assert.Equal((3_360m, 48_000m, 0.07m), (tb.Amount, tb.Base, tb.Rate));
        Assert.Contains(ta.Steps, s => s.EndsWith("row 1 [TA]: rate 0.06", StringComparison.Ordinal));
        Assert.Contains(ta.Steps, s => s.StartsWith("region TA (location ", StringComparison.Ordinal));

        // A region the table has no row for, no region at all, and a keyed table read by a scheme that is not provincial.
        Assert.Equal(ContributionCalculation.TableRowMissing, Calc(Frozen("TC", Applicable("test_pessi", ProvincialScheme(), tables)), "TEST_PROV_ER", "employer_contribution", lines).Problem);
        Assert.Equal(ContributionCalculation.NoRegion, Calc(Frozen(null, Applicable("test_pessi", ProvincialScheme(), tables)), "TEST_PROV_ER", "employer_contribution", lines).Problem);
        var national = ProvincialScheme() with { Provincial = false };
        Assert.Equal(ContributionCalculation.TableKeyed, Calc(Frozen("TA", Applicable("test_pessi", national, tables)), "TEST_PROV_ER", "employer_contribution", lines).Problem);
    }

    [Fact]
    public void FR_HRM_PAY_20_a_base_below_zero_counts_as_zero_and_an_unkeyed_table_serves_every_region()
    {
        IReadOnlyList<StatutoryLine> lines = [Line("BASIC", "earning", 1_000m, "test_base"), Line("UNPAID", "deduction", 3_000m, "test_base")];
        var outcome = Calc(Frozen("TA", Applicable("test_pessi", ProvincialScheme(), [Rate("test.prov_rate", 0.06m)])), "TEST_PROV_ER", "employer_contribution", lines);
        Assert.Equal((0m, 0m), (outcome.Amount, outcome.Base));
        Assert.Contains(outcome.Steps, s => s == "base below zero (-2000): 0");
    }

    [Fact]
    public void FR_HRM_PAY_20_the_registration_decides_an_employee_without_one_or_exempt_contributes_nothing_with_the_reason()
    {
        var scheme = FixedScheme();
        var none = Frozen(null, new ContributionFrozenScheme("test_eobi", Guid.CreateVersion7(), scheme, ContributionFrozenScheme.NotRegistered, null, [], null, null));
        var exempt = Frozen(null, new ContributionFrozenScheme("test_eobi", Guid.CreateVersion7(), scheme, ContributionFrozenScheme.Exempt, "TEST reason", [], null, null));
        var a = Calc(none, "TEST_EE", "deduction");
        var b = Calc(exempt, "TEST_ER", "employer_contribution");
        Assert.Equal((0m, (string?)null), (a.Amount, a.Problem));
        Assert.Contains(a.Steps, s => s.Contains("no registration", StringComparison.Ordinal));
        Assert.Equal((0m, (string?)null), (b.Amount, b.Problem));
        Assert.Contains(b.Steps, s => s.Contains("exempt: TEST reason", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_20_without_a_scheme_or_with_two_the_employee_is_incomplete_never_zero()
    {
        Assert.Equal(ContributionCalculation.NotFrozen, ContributionCalculation.Calculate(null, Component("TEST_EE", "deduction"), [], FullMonth).Problem);
        Assert.Equal(ContributionCalculation.NoScheme, Calc(Frozen(null), "TEST_EE", "deduction").Problem);
        var unreadable = new ContributionFrozenScheme("test_bad", Guid.CreateVersion7(), null, ContributionFrozenScheme.Applicable, null, [], ContributionCalculation.SchemeInvalid, "x");
        Assert.Equal(ContributionCalculation.SchemeInvalid, Calc(Frozen(null, unreadable), "TEST_EE", "deduction").Problem);
        var twice = Frozen(null, Applicable("test_a", FixedScheme(), FixedTables()), Applicable("test_b", FixedScheme(), FixedTables()));
        Assert.Equal(ContributionCalculation.ComponentShared, Calc(twice, "TEST_EE", "deduction").Problem);
        Assert.Equal(ContributionCalculation.ComponentKind, Calc(Frozen(null, Applicable("test_eobi", FixedScheme(), FixedTables())), "TEST_EE", "earning").Problem);
        Assert.Equal(ContributionCalculation.TableMissing, Calc(Frozen(null, Applicable("test_eobi", FixedScheme(), [Amount("test.fixed_base", 30_000m)])), "TEST_EE", "deduction").Problem);
        Assert.Equal(ContributionCalculation.TableKind, Calc(Frozen(null, Applicable("test_eobi", FixedScheme(), [Rate("test.fixed_base", 1m), .. FixedTables().Skip(1)])), "TEST_EE", "deduction").Problem);
        var frozenProblem = new ContributionFrozenScheme("test_eobi", Guid.CreateVersion7(), FixedScheme(), ContributionFrozenScheme.Applicable, null, [], ContributionCalculation.TableCurrency, "test.x: USD");
        Assert.Equal(ContributionCalculation.TableCurrency, Calc(Frozen(null, frozenProblem), "TEST_EE", "deduction").Problem);
    }

    [Fact]
    public void FR_HRM_PAY_21_a_rate_above_its_limit_table_is_refused_and_each_share_is_rounded_by_the_schemes_unit_and_mode()
    {
        // A TEST ONLY limit of 0.5%: the employee's 1% is above it.
        var limited = Calc(Frozen(null, Applicable("test_pf", FixedScheme(limit: "test.limit"), [.. FixedTables(), Rate("test.limit", 0.005m)])), "TEST_EE", "deduction");
        Assert.Equal(ContributionCalculation.RateAboveLimit, limited.Problem);
        var within = Calc(Frozen(null, Applicable("test_pf", FixedScheme(limit: "test.limit"), [.. FixedTables(), Rate("test.limit", 0.02m)])), "TEST_EE", "deduction");
        Assert.Equal(250m, within.Amount);

        // 25,000 x 0.0123 = 307.5: half up 308, down 307, unit 10 half up 310.
        var tables = new[] { Amount("test.fixed_base", 30_000m), Amount("test.ceiling", 25_000m, "ceiling"), Rate("test.ee_rate", 0.0123m), Rate("test.er_rate", 0.05m) };
        Assert.Equal(308m, Calc(Frozen(null, Applicable("test_x", FixedScheme(), tables)), "TEST_EE", "deduction").Amount);
        Assert.Equal(307m, Calc(Frozen(null, Applicable("test_x", FixedScheme() with { RoundingMode = "down" }, tables)), "TEST_EE", "deduction").Amount);
        Assert.Equal(310m, Calc(Frozen(null, Applicable("test_x", FixedScheme() with { RoundingUnit = 10m }, tables)), "TEST_EE", "deduction").Amount);
    }

    private static JsonElement Parameters(object? @base = null, object? ceiling = null, object? employee = null, object? employer = null, decimal unit = 1m, object? eligibility = null, bool withEligibility = false)
    {
        var p = new Dictionary<string, object?>
        {
            ["purpose"] = "statutory",
            ["provincial"] = true,
            ["base"] = @base ?? new { method = "components", include = BaseFlag },
            ["ceiling"] = ceiling ?? new { method = "table", table = "test.ceiling", proRata = "none" },
            ["employee"] = employee ?? new { method = "rate", rateTable = "test.ee_rate", component = "TEST_EE" },
            ["employer"] = employer ?? new { method = "rate", rateTable = "test.er_rate", component = "TEST_ER", limitTable = "test.limit" },
            ["rounding"] = new { unit, mode = "half_up" },
            ["registrationNumberRequired"] = true,
        };
        if (withEligibility)
        {
            p["eligibility"] = eligibility;
        }

        return JsonSerializer.SerializeToElement(p);
    }

    [Fact]
    public void FR_HRM_PAY_21_FR_HRM_POL_04_the_scheme_type_has_no_default_and_its_check_names_what_the_schema_cannot_say()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new ContributionSchemeCheck()]);
        var type = catalog.Find(ContributionSchemePolicy.PolicyType)!;
        var good = Parameters(withEligibility: true, eligibility: new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } });
        Assert.Empty(catalog.Check(type, good));
        var read = ContributionSchemePolicy.Read(good);
        Assert.Equal(("statutory", true, "components", "table", "test.ceiling", "TEST_EE", "TEST_ER", "test.limit", 1m, "half_up", true),
            (read.Purpose, read.Provincial, read.Base.Method, read.Ceiling.Method, read.Ceiling.Table, read.Employee.Component, read.Employer.Component, read.Employer.LimitTable, read.RoundingUnit, read.RoundingMode, read.RegistrationNumberRequired));
        Assert.Equal(["test.ceiling", "test.ee_rate", "test.er_rate", "test.limit"], read.TableCodes());
        Assert.NotNull(ContributionSchemePolicy.Eligibility(good));
        Assert.Null(ContributionSchemePolicy.Eligibility(Parameters()));

        // Nothing has a default: an empty object names every required parameter; the manifest holds no default.
        using (var empty = JsonDocument.Parse("{}"))
        {
            Assert.Equal(8, catalog.Check(type, empty.RootElement).Count);
        }

        Assert.DoesNotContain("\"default\"", type.Schema.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("many", type.Cardinality);

        Assert.Contains(ContributionSchemePolicy.BaseFields, catalog.Check(type, Parameters(@base: new { method = "components" }))["base.include"]);
        Assert.Contains(ContributionSchemePolicy.BaseFields, catalog.Check(type, Parameters(@base: new { method = "table", table = "test.b" }))["base.proRata"]);
        Assert.Contains(ContributionSchemePolicy.BaseFields, catalog.Check(type, Parameters(@base: new { method = "table", table = "test.b", proRata = "none", include = BaseFlag }))["base.include"]);
        Assert.Contains(ContributionSchemePolicy.FlagInTwoLists, catalog.Check(type, Parameters(@base: new { method = "components", include = BaseFlag, exclude = BaseFlag }))["base.include"]);
        Assert.Contains(ContributionSchemePolicy.CeilingFields, catalog.Check(type, Parameters(ceiling: new { method = "none", table = "test.c" }))["ceiling.table"]);
        Assert.Contains(ContributionSchemePolicy.CeilingFields, catalog.Check(type, Parameters(ceiling: new { method = "table" }))["ceiling.table"]);
        Assert.Contains(ContributionSchemePolicy.ShareFields, catalog.Check(type, Parameters(employee: new { method = "rate", rateTable = "test.r" }))["employee.component"]);
        Assert.Contains(ContributionSchemePolicy.ShareFields, catalog.Check(type, Parameters(employee: new { method = "none", component = "X" }))["employee.component"]);
        Assert.Contains(ContributionSchemePolicy.NoShare, catalog.Check(type, Parameters(employee: new { method = "none" }, employer: new { method = "none" }))["employee.method"]);
        Assert.Contains(ContributionSchemePolicy.SameComponent, catalog.Check(type, Parameters(employer: new { method = "rate", rateTable = "test.r", component = "test_ee" }))["employer.component"]);
        Assert.Contains(ContributionSchemePolicy.RoundingUnitNotPositive, catalog.Check(type, Parameters(unit: 0m))["rounding.unit"]);
        Assert.Contains("eligibility", catalog.Check(type, Parameters(withEligibility: true, eligibility: new { conditions = new[] { new { attribute = "planet", @operator = "in", values = Unknown } } })).Keys);
    }

    [Fact]
    public void FR_HRM_PAY_20_every_contribution_key_and_parameter_title_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var pol = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Policies/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        Assert.All([.. ContributionCalculation.ProblemKeys, .. ContributionSchemePolicy.CheckKeys], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
        var (pen, pur) = (Read(Path.Combine(pol, "policies.en.json")), Read(Path.Combine(pol, "policies.ur.json")));
        var type = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)]).Find(ContributionSchemePolicy.PolicyType)!;
        var titles = System.Text.RegularExpressions.Regex.Matches(type.Schema.GetRawText(), "\"title\":\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(28, titles.Count); // G7 adds how arrears count in the base (1)
        Assert.All([.. titles, "hrm.policy.type.contribution_scheme"], k => Assert.True(pen.ContainsKey(k) && pur.ContainsKey(k), k));
    }

    [Fact]
    public void FR_HRM_PAY_20_the_engine_keeps_a_calculators_base_and_rate_on_the_statutory_line()
    {
        var basic = Guid.CreateVersion7();
        var share = Guid.CreateVersion7();
        var structure = Guid.CreateVersion7();
        var start = new DateOnly(2027, 7, 1);
        var end = new DateOnly(2027, 7, 31);
        static SnapshotVersion V(string method, Dictionary<string, bool> flags) => new(Guid.CreateVersion7(), new DateOnly(2027, 1, 1), null, method, null, [], null, "none", null, null, flags, null);
        var snapshot = new PaySnapshot(
            PayEngine.Version,
            new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2027, 1, start, end, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Guid.CreateVersion7(), "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(start, end)]),
            [], new SnapshotDays(false, []),
            [new SnapshotCompensation(Guid.CreateVersion7(), structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(basic, 40_000m, null, null)])],
            [new SnapshotStructureRow(Guid.CreateVersion7(), structure, basic, 1, null, null, true, "PKR", new DateOnly(2026, 1, 1), null),
             new SnapshotStructureRow(Guid.CreateVersion7(), structure, share, 2, null, null, true, "PKR", new DateOnly(2026, 1, 1), null)],
            [new SnapshotComponent(basic, "BASIC", "earning", 1, [V("fixed", new() { ["test_base"] = true })]),
             new SnapshotComponent(share, "TEST_PROV_ER", "employer_contribution", 2, [V("manual", new() { ["statutory"] = true, ["contribution"] = true })])],
            [], [], [],
            new Dictionary<string, JsonElement>
            {
                ["contribution"] = JsonSerializer.SerializeToElement(Frozen("TB", Applicable("test_pessi", ProvincialScheme(), [RateByRegion("test.prov_rate", ("TA", 0.06m), ("TB", 0.07m))])), PaySnapshotCodec.Options),
            });
        var result = PayEngine.Calculate(snapshot, [new PureContribution()]);
        Assert.True(result.Complete, string.Join(", ", result.Problems.Select(p => p.Key)));
        var line = result.Lines.Single(l => l.Code == "TEST_PROV_ER");
        Assert.Equal((2_800m, 40_000m, 0.07m), (line.Amount, line.Units, line.Rate));
        Assert.Equal(2_800m, result.EmployerCost);
        Assert.Equal(40_000m, result.Net); // an employer share is employer cost, never a deduction
    }

    /// <summary>The calculator's pure part as the engine calls it (the freeze reads the database and is tested in the integration tests).</summary>
    private sealed class PureContribution : IStatutoryCalculator
    {
        public string Code => ContributionCalculation.ContributionFlag;

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault(ContributionCalculation.ContributionFlag);

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context)
        {
            var frozen = context.Frozen!.Value.Deserialize<ContributionFrozen>(PaySnapshotCodec.Options);
            var o = ContributionCalculation.Calculate(frozen, context.Component, context.Lines, context.Inputs);
            return new StatutoryOutcome(o.Amount, o.Problem, o.Steps, null, false, o.Base, o.Rate);
        }
    }
}
