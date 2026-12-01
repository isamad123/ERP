using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Pure rules of slice S1.36b: declaration and previous-employer checks (FR-HRM-PAY-19, -22), the verifier's decision (FR-XM-32 is the service's), the tax year of a
/// date, the <c>statutory_table</c> pack object's shape and normal form (R-405), and the texts of every key in both languages.
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law (AS-4, R-002, R-235).</para>
/// </summary>
public sealed class TaxDeclarationUnitTests
{
    [Fact]
    public void FR_HRM_PAY_19_a_verified_amount_lies_between_zero_and_the_declared_amount_and_a_reason_explains_less_or_a_rejection()
    {
        Assert.Null(TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null), 100m));
        Assert.Null(TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 0m, "no proof of payment"), 100m));
        Assert.Equal(("verifiedAmount", TaxDeclarationRules.VerifiedAboveDeclared), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100.01m, null), 100m));
        Assert.Equal(("reason", TaxDeclarationRules.ReasonRequired), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 60m, " "), 100m));
        Assert.Equal(("verifiedAmount", TaxDeclarationRules.AmountInvalid), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", -1m, "x"), 100m));
        Assert.Equal(("verifiedAmount", TaxDeclarationRules.Required), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", null, "x"), 100m));
        Assert.Equal(("reason", TaxDeclarationRules.ReasonRequired), TaxDeclarationRules.CheckDecision(new TaxLineDecision("reject", null, null), 100m));
        Assert.Null(TaxDeclarationRules.CheckDecision(new TaxLineDecision("reject", null, "not a credit kind of this year"), 100m));
        Assert.Equal(("decision", TaxDeclarationRules.DecisionInvalid), TaxDeclarationRules.CheckDecision(new TaxLineDecision("approve", 1m, null), 100m));
        Assert.Equal(("reason", TaxDeclarationRules.ReasonTooLong), TaxDeclarationRules.CheckDecision(new TaxLineDecision("reject", null, new string('x', 501)), 100m));
    }

    [Fact]
    public void FR_HRM_PAY_19_FR_HRM_PAY_22_amounts_are_exact_decimals_of_at_most_two_places_and_the_tax_year_is_the_year_it_starts()
    {
        Assert.Null(TaxDeclarationRules.CheckAmount(1_234.56m, zeroAllowed: false));
        Assert.Equal(TaxDeclarationRules.AmountInvalid, TaxDeclarationRules.CheckAmount(0m, zeroAllowed: false));
        Assert.Null(TaxDeclarationRules.CheckAmount(0m, zeroAllowed: true));
        Assert.Equal(TaxDeclarationRules.AmountInvalid, TaxDeclarationRules.CheckAmount(1.005m, zeroAllowed: true));
        Assert.Equal(TaxDeclarationRules.AmountInvalid, TaxDeclarationRules.CheckAmount(TaxDeclarationRules.MostAmount + 1, zeroAllowed: true));
        Assert.Equal(TaxDeclarationRules.Required, TaxDeclarationRules.CheckAmount(null, zeroAllowed: true));

        // TEST start month 7: 30 June 2028 is in the tax year that started in 2027; 1 July 2028 starts 2028. Start month 1: the calendar year.
        Assert.Equal(2027, TaxDeclarationRules.TaxYearOf(new DateOnly(2028, 6, 30), 7));
        Assert.Equal(2028, TaxDeclarationRules.TaxYearOf(new DateOnly(2028, 7, 1), 7));
        Assert.Equal(2028, TaxDeclarationRules.TaxYearOf(new DateOnly(2028, 1, 1), 1));
    }

    private static Erp.Kernel.Contracts.Packs.IPackObjectHandler TableHandler() => HrmPackHandlers.Default.Single(h => h.ObjectType == TaxNames.TablePackObjectType);

    private static JsonObject TestTable() => JsonNode.Parse("""
        {"kind": "slab", "description": {"en": "TEST ONLY fictional slabs", "ur": "صرف آزمائش"},
         "rows": [{"seq": 2, "lowerBound": 600000.0000, "upperBound": 1200000, "fixedAmount": 0, "rate": 0.0500000000},
                  {"seq": 1, "lowerBound": 0, "upperBound": 600000, "fixedAmount": 0, "rate": 0}]}
        """)!.AsObject();

    [Fact]
    public void FR_HRM_POL_04_FR_HRM_PAY_21_a_statutory_table_pack_object_is_checked_and_normalized_whatever_the_scale_of_its_numbers()
    {
        var handler = TableHandler();
        Assert.Equal("hrm", handler.ModuleId);
        Assert.Equal(Erp.Kernel.Contracts.Packs.PackObjectScope.Customer, handler.Scope);
        Assert.Null(handler.Validate("test.slab/2030-07-01", TestTable()));
        var normal = handler.Normalize(TestTable());
        Assert.Equal(1, normal["rows"]![0]!["seq"]!.GetValue<int>());
        Assert.Equal("600000", normal["rows"]![1]!["lowerBound"]!.ToJsonString());
        Assert.Equal("0.05", normal["rows"]![1]!["rate"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(normal, handler.Normalize(normal)));

        Assert.NotNull(handler.Validate("test.slab", TestTable())); // no date
        Assert.NotNull(handler.Validate("Test Slab/2030-07-01", TestTable()));
        Assert.NotNull(handler.Validate("test.slab/2030-13-01", TestTable()));
        var bad = TestTable();
        bad["kind"] = "formula";
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad));
        bad = TestTable();
        bad["rows"]![0]!["upperBound"] = 1;
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad)); // lower above upper
        bad = TestTable();
        bad["rows"]![0]!["seq"] = 1;
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad)); // seq repeated
        bad = TestTable();
        bad["rows"]![0]!.AsObject().Remove("fixedAmount");
        bad["rows"]![0]!.AsObject().Remove("rate");
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad));
        bad = TestTable();
        bad["extra"] = 1;
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad));

        // More places than the columns keep (review S1.36b finding 8): amounts 4, rates 10; the database would round them silently.
        bad = TestTable();
        bad["rows"]![0]!["fixedAmount"] = 0.00001m;
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad));
        bad = TestTable();
        bad["rows"]![0]!["rate"] = 0.00000000001m;
        Assert.NotNull(handler.Validate("test.slab/2030-07-01", bad));
        Assert.True(TaxDeclarationRules.Fits(0.0000000001m, TaxDeclarationRules.RatePlaces));
        Assert.True(TaxDeclarationRules.Fits(1.50000m, TaxDeclarationRules.AmountPlaces));
        Assert.True(TaxDeclarationRules.Fits(999_999_999_999_999.9999m, TaxDeclarationRules.AmountPlaces));
        Assert.False(TaxDeclarationRules.Fits(1_000_000_000_000_000m, TaxDeclarationRules.AmountPlaces));
    }

    [Fact]
    public void FR_HRM_PAY_19_every_tax_key_of_part_b_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(folder, "pay.en.json")), Read(Path.Combine(folder, "pay.ur.json")));
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        var used = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/Tax"), "*.cs")
            .Append(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Application/Payroll/TaxDeclarations.cs"))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.tax\\.[a-z_.]+|hrm\\.tax\\.change\\.detail\\.[a-z_]+)\"").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used.Concat(TaxDeclarationRules.Keys), k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
        Assert.All(TaxPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));
        Assert.All(ur.Where(p => used.Contains(p.Key)).Select(p => p.Value), v => Assert.Matches(@"\p{IsArabic}", v));
    }
}
