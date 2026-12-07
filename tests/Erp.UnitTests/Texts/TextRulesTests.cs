using Erp.Kernel.Application.Texts;
using Erp.Kernel.Contracts.Texts;
using Erp.Kernel.Infrastructure.Texts;

namespace Erp.UnitTests.Texts;

/// <summary>The placeholder rule of a text override (slice S1.19c, CR-127; FR-KRN-LOC-07), the same rule as the completeness gate, and the sheet format.</summary>
public sealed class TextRulesTests
{
    [Theory]
    [InlineData("Hello {name}", "Salam {name}")]
    [InlineData("{count, plural, one {# task} other {# tasks}}", "{count, plural, one {# kaam} other {# kaam}}")]
    [InlineData("{count, plural, one {# task} other {# tasks}}", "{count, plural, =0 {none} one {# task} other {# tasks}}")]
    [InlineData("It''s '{literal}' for {name}", "It''s '{x}' for {name}")]
    [InlineData("Open <b>{name}</b>", "Kholen <b>{name}</b>")]
    [InlineData("{kind, select, a {A} other {C}}", "{kind, select, other {C} a {A}}")]
    [InlineData("Total {amount, number}", "Kul {amount, number}")]
    public void FR_KRN_LOC_07_a_text_that_keeps_the_arguments_is_accepted(string shipped, string text) =>
        Assert.Empty(TextRules.Differences(TextCatalogues.Web, shipped, text));

    [Theory]
    [InlineData("Hello {name}", "Hello", "The text is missing {name}")]
    [InlineData("Hello {name}", "Hello {name} {other}", "The text has {other} which the shipped text does not")]
    [InlineData("{count, plural, one {# task} other {# tasks}}", "{count} tasks", "{count} is plural in the shipped text and simple in the new text")]
    [InlineData("{kind, select, a {A} b {B} other {C}}", "{kind, select, a {A} other {C}}", "{kind} select branches differ")]
    [InlineData("Hello {name}", "Hello {name", "The text is not valid ICU")]
    [InlineData("{n, plural, one {x} other {y}}", "{n, plural, one {x}}", "The text is not valid ICU")]
    [InlineData("Open <b>{name}</b>", "Open {name}", "The text is missing {<b>}")]
    public void FR_KRN_LOC_07_a_text_that_loses_or_adds_an_argument_names_the_difference(string shipped, string text, string expected) =>
        Assert.Contains(TextRules.Differences(TextCatalogues.Web, shipped, text), d => d.StartsWith(expected, StringComparison.Ordinal));

    [Fact]
    public void FR_KRN_LOC_07_a_server_text_keeps_its_braces_and_a_label_takes_none()
    {
        Assert.Empty(TextRules.Differences(TextCatalogues.Server, "Problem {code}", "Masla {code}"));
        Assert.NotEmpty(TextRules.Differences(TextCatalogues.Server, "Problem {code}", "Masla"));
        Assert.NotEmpty(TextRules.Differences(TextCatalogues.Server, "Problem {code}", "Masla {code} {more}"));
        Assert.Empty(TextRules.Differences(TextCatalogues.Label, "Name", "Full name"));
        Assert.NotEmpty(TextRules.Differences(TextCatalogues.Label, "Name", "Full {name}"));
    }

    [Theory]
    [InlineData("nav.home", true)]
    [InlineData("fields.hrm.persons.legal_name", true)]
    [InlineData("", false)]
    [InlineData("1abc", false)]
    [InlineData("has space", false)]
    public void FR_KRN_LOC_07_a_key_is_the_shape_the_product_writes(string key, bool valid) => Assert.Equal(valid, TextRules.ValidKey(key));

    [Fact]
    public void FR_KRN_LOC_07_a_value_is_trimmed_and_refused_when_empty_long_or_holding_a_control_character()
    {
        Assert.Equal("Start", TextRules.CleanValue("  Start "));
        Assert.Null(TextRules.CleanValue("   "));
        Assert.Null(TextRules.CleanValue(new string('x', TextCatalogues.ValueLength + 1)));
        Assert.Null(TextRules.CleanValue("a\u0007b"));
        Assert.NotNull(TextRules.CleanValue(new string('x', TextCatalogues.ValueLength)));
    }

    private static TextEntry Entry(string key, string en, string ur, string? enOverride = null, string? urOverride = null, DateOnly? reviewed = null) =>
        new("web", key, new TextLanguageValue(en, enOverride, null, null), new TextLanguageValue(ur, urOverride, reviewed, null));

    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    public void FR_KRN_LOC_07_a_sheet_reads_back_what_was_written_with_urdu_commas_quotes_and_a_leading_equals_sign(string format)
    {
        var entries = new[]
        {
            Entry("a.one", "One, \"1\"", "ایک", "Uno, \"1\"", null, new DateOnly(2026, 12, 7)),
            Entry("a.two", "=Two", "دو", null, "ڈبل"),
            Entry("a.three", "Three\nline", "تین"),
        };
        var sheet = TextSheetFormat.Write(entries, format, "Texts of test");
        Assert.Equal("texts." + format, sheet.FileName);
        var rows = TextSheetFormat.Read(sheet.Content, sheet.FileName);
        Assert.NotNull(rows);
        Assert.Equal(3, rows!.Count);
        Assert.Equal(new SheetRow("web", "a.one", "Uno, \"1\"", "ایک", new DateOnly(2026, 12, 7)), rows[0]);
        Assert.Equal("=Two", rows[1].English);
        Assert.Equal("ڈبل", rows[1].Urdu);
        Assert.Equal("Three\nline", rows[2].English);
    }

    [Fact]
    public void FR_KRN_LOC_07_a_file_that_is_not_a_text_sheet_is_refused_without_throwing()
    {
        Assert.Null(TextSheetFormat.Read([1, 2, 3], "texts.xlsx"));
        Assert.Null(TextSheetFormat.Read("a,b\n1,2\n"u8.ToArray(), "texts.csv"));
        Assert.Null(TextSheetFormat.Read([], "texts.csv"));
    }
}
