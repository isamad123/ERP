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

    private static readonly TemplateFieldDefinition[] Fields =
    [
        new("batch.number", "text", TemplateFieldClasses.General), new("company.iban", "text", TemplateFieldClasses.Personal), new("company.account_title", "text", TemplateFieldClasses.General),
        new("lines[].account_title", "text", TemplateFieldClasses.Personal), new("lines[].iban", "text", TemplateFieldClasses.Personal), new("lines[].iban_if_any", "text", TemplateFieldClasses.Personal),
        new("lines[].amount", "money", TemplateFieldClasses.Salary),
    ];

    private static string LimitOf(string body, string path = "lines[].account_title")
    {
        var limit = TemplateLayout.Limits(body, Fields).SingleOrDefault(l => l.Path == path);
        return limit is null ? "not printed" : limit.Characters + (limit.MaxLength is { } n ? $" <{n}" : string.Empty);
    }

    [Theory]
    [InlineData("{{ line.account_title }},{{ line.iban }}", ",")]
    [InlineData("{{ line.iban }} ; {{ line.account_title }}", ";")]
    [InlineData("{{ line.iban }}/{{ line.account_title }}", "/")] // a sign alone between two fields divides them, whichever it is
    [InlineData("D|{{ line.account_title }}|END", "|")]
    [InlineData("({{ line.account_title }}) - salary", "")] // text around a field, no sign files divide with
    [InlineData("{{ line.account_title }}\t{{ line.iban }}", "\t")]
    [InlineData("{{ line.account_title }}{{ \"\\t\" }}{{ line.iban }}", "\t")]
    [InlineData("{{ line.account_title + \";\" + line.iban }}", ";")]
    [InlineData("{{ sep = \";\" }}\n{{ line.account_title }}{{ sep }}{{ line.iban }}", ";")]
    [InlineData("\"{{ line.account_title }}\",\"{{ line.iban }}\"", "\"")] // in quotation marks: a comma is fine, a quotation mark is not
    [InlineData("\"{{ line.account_title | string.replace \"\\\"\" \"\" }}\",\"{{ line.iban }}\"", "")]
    [InlineData("{{ line.account_title | csv }},{{ line.iban }}", "")]
    [InlineData("{{ line.account_title | string.replace \",\" \" \" }},{{ line.iban }}", "")] // the layout takes the sign out itself
    [InlineData("{{ line.amount | math.format \"#,##0.00\" }}{{ line.account_title }}", "")]
    [InlineData("{{ line.account_title | string.pad_right 30 }}{{ line.iban | string.pad_right 24 }}", " <30")]
    [InlineData("{{ line.account_title | string.slice 0 30 | string.pad_right 30 }}{{ line.iban }}", "")]
    [InlineData("{{ if line.account_title }}X{{ end }};{{ line.iban }}", "not printed")]
    [InlineData("{{ t = line.account_title }}\n{{ line.iban }}|{{ t }}", ";|")] // a value under a name of its own may stand anywhere
    [InlineData("{{ capture c }}{{ line.account_title }}{{ end }}\n{{ line.iban }};{{ c }}", ";")]
    [InlineData("{{ line.account_title\n\";\"\nline.iban }}", ";")]
    [InlineData("{{ line.iban }};\n{{- line.account_title }}", ";")] // the line break is taken out, so both stand on one line
    public void G23_R_3795_the_signs_that_divide_the_fields_where_a_field_is_printed_are_read_from_the_layout(string line, string limit) =>
        Assert.Equal(limit, LimitOf("Batch;{{ batch.number }}\n{{ for line in lines }}" + line + "\n{{ end }}"));

    [Fact]
    public void G23_R_3795_a_header_is_judged_by_its_own_line_and_a_value_fits_when_it_keeps_to_one_line_the_signs_and_the_width()
    {
        const string layout = "{{ company.account_title }}|{{ batch.number }}\n{{ for line in lines }}{{ line.account_title }},{{ line.iban }}\n{{ end }}";
        Assert.Equal(("|", ","), (LimitOf(layout, "company.account_title"), LimitOf(layout)));
        Assert.All(new[] { null, "", "Khan & Sons (Pvt.) Ltd - 2", "سلمان خان" }, v => Assert.True(Hrm.Application.Payroll.PaymentChecks.Fits(v, ",", 30), v));
        Assert.All(new[] { "a,b", "a\nb", "a\rb", "a\tb", "a\u0085b", "a\u2028b", new string('x', 31) }, v => Assert.False(Hrm.Application.Payroll.PaymentChecks.Fits(v, ",", 30), v));
    }

    [Fact]
    public void G23_R_3795_a_value_written_as_one_field_of_a_comma_separated_file_reads_back_as_it_was()
    {
        string File(string? title) => TemplateSandbox.Render("{{ t | csv }}", new Dictionary<string, object?> { ["t"] = title }, TemplateFormats.Csv, "en", Now, false, CancellationToken.None);
        Assert.Equal(("Ali", "\"Khan, Ali\"", "\"Ali \"\"Jr\"\"\"", string.Empty), (File("Ali"), File("Khan, Ali"), File("Ali \"Jr\""), File(null)));
    }

    [Fact]
    public void G23_R_3797_a_field_outside_the_list_is_not_taken_for_the_field_of_a_line_unless_the_name_is_a_loops_own()
    {
        static IEnumerable<string> Used(string body) => TemplateSandbox.UsedFields(body, Fields).Select(f => f.Path);
        Assert.Equal(["company.iban", "lines[].iban_if_any"], Used("{{ company.iban }}\n{{ for line in lines }}{{ line.iban_if_any }}{{ end }}"));
        Assert.Contains("lines[].iban", Used("{{ company.iban }}{{ for line in lines }}{{ line.iban }}{{ end }}"));
        Assert.Contains("lines[].iban", Used("{{ for company in lines }}{{ company.iban }}{{ end }}")); // the class of a field is never missed
        Assert.Contains("lines[].iban", Used("{{ company = lines[0] }}{{ company.iban }}"));
    }
}
