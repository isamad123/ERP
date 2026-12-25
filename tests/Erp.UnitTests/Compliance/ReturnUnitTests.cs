using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts.Compliance;

namespace Erp.UnitTests.Compliance;

/// <summary>
/// Pure rules of returns and tax certificates (slice S1.46b; FR-HRM-CPL-02, CPL-05, FR-XM-05). No statutory layout, rate or threshold appears: every number is a fictional TEST value and the templates name
/// fictional document layouts (AS-4, R-002).
/// </summary>
public sealed class ReturnUnitTests
{
    private static JsonObject O(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    [InlineData("return", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"run_results"}""", true)]
    [InlineData("return", "pdf", """{"documentTemplate":"test_layout"}""", """{"source":"contribution_shares","scheme":"test_scheme"}""", true)]
    [InlineData("certificate", "pdf", """{"documentTemplate":"test_layout"}""", """{"source":"tax_year_totals"}""", true)]
    [InlineData("return", "xlsx", """{"documentTemplate":"test_layout"}""", """{"source":"run_results"}""", false)] // the kernel writes csv and pdf documents
    [InlineData("certificate", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"tax_year_totals"}""", false)]
    [InlineData("return", "csv", """{"columns":[]}""", """{"source":"run_results"}""", false)] // a layout of columns is the register's, not a return's
    [InlineData("return", "csv", """{"documentTemplate":"bad code"}""", """{"source":"run_results"}""", false)]
    [InlineData("return", "csv", """{"documentTemplate":"test_layout","extra":1}""", """{"source":"run_results"}""", false)]
    [InlineData("return", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"tax_year_totals"}""", false)]
    [InlineData("certificate", "pdf", """{"documentTemplate":"test_layout"}""", """{"source":"run_results"}""", false)]
    [InlineData("return", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"run_results","scheme":"x"}""", false)] // a scheme goes only with contribution shares
    [InlineData("return", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"run_results","other":1}""", false)]
    [InlineData("register", "csv", """{"documentTemplate":"test_layout"}""", """{"source":"run_results"}""", false)]
    public void FR_HRM_CPL_02_a_return_or_certificate_template_is_a_document_layout_code_and_one_known_data_source(string kind, string fileType, string layout, string sources, bool valid) =>
        Assert.Equal(valid, ReturnRules.CheckTemplate(kind, fileType, O(layout), O(sources)) is null);

    [Fact]
    public void FR_HRM_CPL_02_a_template_without_a_layout_or_source_is_refused()
    {
        Assert.NotNull(ReturnRules.CheckTemplate("return", "csv", null, O("""{"source":"run_results"}""")));
        Assert.NotNull(ReturnRules.CheckTemplate("return", "csv", O("""{"documentTemplate":"test_layout"}"""), null));
        Assert.NotNull(ReturnRules.CheckTemplate("return", null, O("""{"documentTemplate":"test_layout"}"""), O("""{"source":"run_results"}""")));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(7, 8)]
    public void FR_XM_05_a_regeneration_is_the_next_version_and_earlier_versions_stay(int? highest, int expected) => Assert.Equal(expected, ReturnRules.NextVersion(highest));

    [Fact]
    public void FR_HRM_CPL_05_a_tax_year_is_closed_only_when_it_has_periods_and_all_of_them_are_closed()
    {
        Assert.False(ReturnRules.IsClosedYear([]));
        Assert.False(ReturnRules.IsClosedYear(["closed", "open"]));
        Assert.False(ReturnRules.IsClosedYear(["closed", "processing"]));
        Assert.True(ReturnRules.IsClosedYear(["closed", "closed", "closed"]));
    }

    [Fact]
    public void FR_HRM_CPL_05_the_figures_are_the_sums_and_the_latest_year_to_date_values_the_engine_stored_with_the_separate_rate_figures_inside_them_once()
    {
        // Three fictional TEST periods. The year-to-date values are the stored ones of the latest period, nothing is worked out again. As the engine stores them (TaxCalculation), they hold the
        // separate-rate income and tax from the month these were paid; the slab figures are the rest (S1.83b, R-2144: this test expected them to be added a second time, 3,500 and 110).
        CertificateResult R(int month, decimal gross, decimal ded, decimal net, decimal taxableYtd, decimal taxYtd, decimal sepIncome = 0m, decimal sepTax = 0m) =>
            new(new DateOnly(2026, month, 1), gross, ded, net, 0m, taxableYtd, taxYtd, sepIncome, sepTax, null, new DateTimeOffset(2026, month, 25, 9, 0, 0, TimeSpan.Zero));
        var f = ReturnRules.Figures(
            [R(9, 1000m, 100m, 900m, 3000m, 70m), R(7, 1000m, 100m, 900m, 1000m, 10m), R(8, 1000m, 120m, 880m, 2000m, 60m, 500m, 40m)],
            [new PreviousEmployerLine(7000m, 70m), new PreviousEmployerLine(500m, 5m)]);
        Assert.Equal(3000m, f.Gross);
        Assert.Equal(320m, f.Deductions);
        Assert.Equal(2680m, f.Net);
        Assert.Equal(2500m, f.SlabTaxableIncome); // the latest period (September) holds the stored year to date, 3,000 and 70
        Assert.Equal(30m, f.SlabTax);
        Assert.Equal(500m, f.SeparateTaxedIncome);
        Assert.Equal(40m, f.SeparateTax);
        Assert.Equal(3000m, f.TaxableIncome);
        Assert.Equal(70m, f.TaxDeducted);
        Assert.Equal(3, f.Periods);
        Assert.Equal(7500m, f.PreviousEmployerTaxableIncome); // shown apart, never added to this employer's figures
        Assert.Equal(75m, f.PreviousEmployerTaxDeducted);
    }

    [Fact]
    public void FR_HRM_CPL_05_no_results_give_zero_figures_and_the_json_keeps_exact_decimal_text()
    {
        var f = ReturnRules.Figures([], []);
        Assert.Equal(0m, f.Gross);
        Assert.Equal(0, f.Periods);
        var json = ReturnRules.ToJson(ReturnRules.Figures([new CertificateResult(new DateOnly(2026, 7, 1), 1234.5m, 0m, 1234.5m, 0m, 1234.5m, 12.3456m, 0m, 0m, null, DateTimeOffset.UnixEpoch)], []), "TEST");
        Assert.Equal("1234.5000", json["gross"]!.GetValue<string>());
        Assert.Equal("TEST", json["currency"]!.GetValue<string>());
        Assert.Equal("12.3456", json["taxDeducted"]!.GetValue<string>());
        Assert.Equal(JsonValueKind.String, JsonSerializer.SerializeToElement(json["taxableIncome"]).ValueKind); // money is never a float
    }

    [Fact]
    public void FR_HRM_CPL_05_the_texts_of_the_new_permissions_and_refusals_exist_in_both_languages_and_every_permission_is_declared()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Modules", "Hrm");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "Erp.Hrm.Contracts", "Compliance", "Localization", "compliance.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "Erp.Hrm.Contracts", "Compliance", "Localization", "compliance.ur.json")))!;
        var declared = File.ReadAllText(Path.Combine(folder, "Erp.Hrm.Infrastructure", "Access", "permissions.json"));
        Assert.All(ReturnPermissions.HandWritten, c =>
        {
            Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c);
            Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal);
        });
        foreach (var field in typeof(ReturnErrors).GetFields().Where(f => f.IsLiteral))
        {
            var key = (string)field.GetRawConstantValue()!;
            Assert.True(en.ContainsKey(key) && ur.ContainsKey(key), key);
        }
    }
}
