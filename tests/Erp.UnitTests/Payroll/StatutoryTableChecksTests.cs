using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>What the lines of a table say about each other (G24, B96, R-3857; FR-HRM-PAY-17, -21). TEST figures.</summary>
public sealed class StatutoryTableChecksTests
{
    private static TableLine L(int seq, decimal? lower, decimal? upper, decimal? rate = 0.1m, string? key = null, string? currency = null) => new(seq, lower, upper, rate, key, currency);

    [Fact]
    public void G24_FR_HRM_PAY_17_two_lines_for_one_amount_are_found_and_bands_that_only_touch_are_not()
    {
        Assert.Null(StatutoryTableChecks.Overlap([L(1, 0, 600), L(2, 600, 1200), L(3, 1200, null)]));
        Assert.Equal(2, StatutoryTableChecks.Overlap([L(1, 0, 600), L(2, 599.99m, 1200)])!.Seq);
        Assert.Equal(3, StatutoryTableChecks.Overlap([L(1, 600, null), L(2, null, 100), L(3, 700, 800)])!.Seq); // inside an open band
        Assert.Equal(2, StatutoryTableChecks.Overlap([L(1, null, null), L(2, null, null)])!.Seq); // the same key twice
        Assert.Null(StatutoryTableChecks.Overlap([L(1, null, null, key: "TA"), L(2, null, null, key: "TB"), L(3, null, null)]));
    }

    [Fact]
    public void G24_R3913_FR_HRM_PAY_17_a_line_without_a_currency_is_a_line_of_the_same_table_and_a_second_currency_is_found()
    {
        Assert.Equal(2, StatutoryTableChecks.Overlap([L(1, 0, 600), L(2, 500, 1200, currency: "AAA")])!.Seq);
        Assert.Equal(2, StatutoryTableChecks.Overlap([L(1, 0, 600, currency: "AAA"), L(2, 0, 600, currency: "BBB")])!.Seq);
        Assert.Empty(StatutoryTableChecks.Warnings("slab", [L(1, 0, 600, 0m), L(2, 600, null, currency: "AAA")])); // a right table whose first band has no amount and no currency
        Assert.Equal([("gap", "600 – 700")], StatutoryTableChecks.Warnings("slab", [L(1, 0, 600), L(2, 700, null, currency: "AAA")]).Select(w => (w.Code, w.Value)));
        Assert.Null(StatutoryTableChecks.SecondCurrency([L(1, 0, 600), L(2, 600, 900, currency: "AAA"), L(3, 900, null), L(4, null, null, key: "TA", currency: "AAA")]));
        Assert.Equal(3, StatutoryTableChecks.SecondCurrency([L(1, 0, 600), L(2, 600, 900, currency: "AAA"), L(3, 900, null, currency: "BBB")])!.Seq);
    }

    [Fact]
    public void G24_FR_HRM_PAY_17_a_gap_an_open_end_and_a_rate_above_one_are_warnings_in_the_order_of_the_lines()
    {
        Assert.Empty(StatutoryTableChecks.Warnings("slab", [L(1, 0, 600, 0m), L(2, 600, null, 1m)])); // 100% is not above it
        var found = StatutoryTableChecks.Warnings("slab", [L(1, 100, 600), L(2, 700, 1200, 5m), L(3, 1200, 1500.5m)]);
        Assert.Equal([("below_first", "100"), ("gap", "600 – 700"), ("rate_above_one", "2: 500%"), ("above_last", "1500.5")], found.Select(w => (w.Code, w.Value)));
        Assert.Equal([("gap", "TA: 600 – 700"), ("below_first", "TB: 5")],
            StatutoryTableChecks.Warnings("slab", [L(1, null, 600, key: "TA"), L(2, 700, null, key: "TA"), L(3, 5, null, key: "TB")]).Select(w => (w.Code, w.Value)));
        // Only a slab is read by its bounds: a single rate has none.
        Assert.Equal([("rate_above_one", "1: 1.5%".Replace("1.5", "150", StringComparison.Ordinal))], StatutoryTableChecks.Warnings("rate", [L(1, null, null, 1.5m)]).Select(w => (w.Code, w.Value)));
    }

    [Theory]
    [InlineData(600_000, 1_200_000, 6000, 0.11, null, "2. 600000 – 1200000: 6000 + 11%")]
    [InlineData(4_100_000, null, null, 0.35, null, "2. 4100000 +: 35%")]
    [InlineData(null, 100, null, 0.0025, null, "2. < 100: 0.25%")]
    [InlineData(null, null, 43000, null, "SD", "2. SD: 43000")]
    public void G24_FR_XM_32_a_line_is_written_for_the_second_person_in_figures_only(int? lower, int? upper, int? amount, double? rate, string? key, string expected) =>
        Assert.Equal(expected, StatutoryTableChecks.Line(new TaxTableRowInput(2, lower, upper, amount, (decimal?)rate, key, null)));

    [Fact]
    public void G24_FR_HRM_PAY_21_no_shipped_table_has_an_overlap_or_a_warning()
    {
        var root = Erp.CodeGen.RepositoryRoot.Find(AppContext.BaseDirectory);
        var files = Directory.GetFiles(Path.Combine(root, "packs"), "*.json", SearchOption.AllDirectories).Where(f => f.Replace('\\', '/').Contains("/statutory_table/", StringComparison.Ordinal)).ToList();
        Assert.True(files.Count >= 20, $"only {files.Count} tables found");
        foreach (var file in files)
        {
            var value = JsonNode.Parse(File.ReadAllText(file))!["value"]!;
            var lines = value["rows"]!.AsArray().Select(r => L((int)r!["seq"]!, (decimal?)r["lowerBound"], (decimal?)r["upperBound"], (decimal?)r["rate"], (string?)r["key"], (string?)r["currencyCode"])).ToList();
            Assert.True(StatutoryTableChecks.Overlap(lines) is null, file);
            Assert.True(StatutoryTableChecks.Warnings((string)value["kind"]!, lines).Count == 0, file);
        }
    }
}
