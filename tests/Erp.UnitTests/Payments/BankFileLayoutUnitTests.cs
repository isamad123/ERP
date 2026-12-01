using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Documents.Templates;

namespace Erp.UnitTests.Payments;

/// <summary>The bank file template mechanism of slice S1.40a (FR-HRM-PAY-23): a layout is template text, so widths, padding and number formats are data. The layouts here are test layouts, not any bank's.</summary>
public sealed class BankFileLayoutUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, object?> Batch() => new()
    {
        ["batch"] = new Dictionary<string, object?> { ["number"] = "PR-202611-01-B1", ["total_minor"] = 1_250_050L, ["count"] = 2, ["currency"] = "PKR" },
        ["lines"] = new List<object?>
        {
            new Dictionary<string, object?> { ["reference"] = "PR-202611-01-B1/0001", ["iban"] = "PK36MEZN0000000000000001", ["amount"] = 7_500.5m, ["amount_minor"] = 750_050L },
            new Dictionary<string, object?> { ["reference"] = "PR-202611-01-B1/0002", ["iban"] = "PK36MEZN0000000000000002", ["amount"] = 5_000m, ["amount_minor"] = 500_000L },
        },
    };

    [Fact]
    public void FR_HRM_PAY_23_a_fixed_width_layout_pads_and_aligns_every_field_to_its_width()
    {
        const string layout = "H{{ batch.number | string.pad_right 20 }}{{ batch.total_minor | math.format \"000000000000\" }}\n"
            + "{{ for line in lines }}D{{ line.reference | string.pad_right 24 }}{{ line.iban | string.pad_right 24 }}{{ line.amount_minor | math.format \"000000000000\" }}\n{{ end }}"
            + "T{{ batch.count | math.format \"000000\" }}\n";
        var file = TemplateSandbox.Render(layout, Batch(), TemplateFormats.FixedWidth, "en", Now, false, CancellationToken.None);
        var lines = file.Split('\n');
        Assert.Equal("HPR-202611-01-B1     " + "000001250050", lines[0]);
        Assert.Equal("DPR-202611-01-B1/0001    PK36MEZN0000000000000001" + "000000750050", lines[1]);
        Assert.Equal(1 + 24 + 24 + 12, lines[2].Length); // every detail line has the same width
        Assert.Equal("T000002", lines[3]);
        Assert.Equal(string.Empty, lines[4]);
    }

    [Fact]
    public void FR_HRM_PAY_23_a_delimited_layout_formats_amounts_with_the_templates_own_pattern()
    {
        const string layout = "reference,iban,amount\n{{ for line in lines }}{{ line.reference }},{{ line.iban }},{{ line.amount | math.format \"0.00\" }}\n{{ end }}";
        var file = TemplateSandbox.Render(layout, Batch(), TemplateFormats.Csv, "en", Now, false, CancellationToken.None);
        Assert.Equal("reference,iban,amount\nPR-202611-01-B1/0001,PK36MEZN0000000000000001,7500.50\nPR-202611-01-B1/0002,PK36MEZN0000000000000002,5000.00\n", file);
    }
}
