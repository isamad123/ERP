using System.Text.Json;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Erp.Kernel.Infrastructure.Metadata;

namespace Erp.UnitTests.Letters;

/// <summary>Letter rules and manifests (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08, FR-XM-05).</summary>
public sealed class LetterUnitTests
{
    private static readonly TemplateFieldDefinition Salary = new("salary.gross", "text", TemplateFieldClasses.Salary);

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Erp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    /// <summary>Every field a letter's template can name: the standard ones, the final settlement's and the salary's (G9).</summary>
    private static IReadOnlyCollection<TemplateFieldDefinition> Catalogue { get; } = [.. LetterRules.StandardFields, .. SettlementLetterCatalog.Fields, .. SalaryLetterCatalog.Fields];

    private static JsonElement Attributes(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void FR_HRM_DOC_05_a_type_reads_approval_and_self_service_and_a_self_service_type_never_needs_approval()
    {
        var catalogue = LetterRules.StandardFields;
        var approval = LetterRules.TypeOf("confirmation", new Dictionary<string, string>(), Attributes("""{"needsApproval":true,"selfService":true,"eventKinds":["confirmation"]}"""), true, Guid.Empty, 1, catalogue);
        Assert.True(approval.NeedsApproval);
        Assert.False(approval.SelfService);
        Assert.Equal(["confirmation"], approval.EventKinds);
        var self = LetterRules.TypeOf("experience", new Dictionary<string, string>(), Attributes("""{"selfService":true}"""), true, Guid.Empty, 1, catalogue);
        Assert.True(self.SelfService);
        Assert.False(self.NeedsApproval);
        Assert.DoesNotContain(self.Fields, f => f.StartsWith("salary", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_DOC_08_a_type_with_any_salary_class_merge_field_contains_salary()
    {
        IReadOnlyCollection<TemplateFieldDefinition> catalogue = [.. LetterRules.StandardFields, Salary];
        var plain = LetterRules.TypeOf("experience", new Dictionary<string, string>(), Attributes("""{"fields":["employee.full_name"]}"""), true, Guid.Empty, 1, catalogue);
        Assert.False(plain.ContainsSalary);
        var salary = LetterRules.TypeOf("salary_certificate", new Dictionary<string, string>(), Attributes("""{"fields":["employee.full_name","salary.gross"]}"""), true, Guid.Empty, 1, catalogue);
        Assert.True(salary.ContainsSalary);
        // Without declared fields a letter takes every general and personal field and never a salary one.
        Assert.False(LetterRules.TypeOf("x", new Dictionary<string, string>(), default, true, Guid.Empty, 1, catalogue).ContainsSalary);
    }

    [Fact]
    public void FR_HRM_DOC_04_a_type_write_is_checked_against_the_catalogue_and_its_code()
    {
        var catalogue = LetterRules.StandardFields;
        Assert.Empty(LetterRules.CheckType(new LetterTypeWrite("good_code", null, true, false, ["employee.full_name"], null, null, null), catalogue, true));
        Assert.Contains("fields", LetterRules.CheckType(new LetterTypeWrite("a", null, null, null, ["no.such"], null, null, null), catalogue, true).Keys);
        Assert.Contains("code", LetterRules.CheckType(new LetterTypeWrite("Bad Code", null, null, null, null, null, null, null), catalogue, true).Keys);
        Assert.Contains("selfService", LetterRules.CheckType(new LetterTypeWrite("a", null, true, true, null, null, null, null), catalogue, true).Keys);
    }

    [Fact]
    public void FR_HRM_DOC_04_values_nest_by_path_and_a_draft_number_is_a_placeholder_no_scheme_gives()
    {
        var nested = LetterRules.Nest([new("employee.full_name", "A B"), new("employee.unit", "Sales"), new("company.name", "Co")]);
        Assert.Equal("A B", ((Dictionary<string, object?>)nested["employee"]!)["full_name"]);
        var id = Guid.CreateVersion7();
        Assert.True(LetterRules.IsPlaceholder(LetterRules.Placeholder(id)));
        Assert.False(LetterRules.IsPlaceholder("LTR-2026-00001"));
        Assert.False(LetterRules.CanCancel(LetterStatuses.PendingApproval));
        Assert.True(LetterRules.CanCancel(LetterStatuses.Issued));
        Assert.Equal("letter_confirmation", LetterRules.TemplateCode("confirmation"));
    }

    [Fact]
    public void FR_HRM_DOC_04_every_shipped_letter_type_has_a_sample_template_in_both_languages_that_uses_only_catalogue_fields()
    {
        var lists = OptionListSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", OptionListSetup.FileName)));
        var list = Assert.Single(lists, l => l.Code == LetterEvents.TypeList);
        Assert.Equal(15, list.Items.Count); // S1.43: the settlement statement and the full-and-final letter (ruling Q5)
        var templates = TemplateSeedSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", TemplateSeedSetup.FileName)));
        var known = Catalogue.Select(f => f.Path.Replace("[]", string.Empty, StringComparison.Ordinal)).SelectMany(p => new[] { p, p[..p.LastIndexOf('.')] }).Concat(["p.pay_name", "p.pay_amount"]).ToHashSet(StringComparer.Ordinal);
        foreach (var item in list.Items)
        {
            Assert.NotNull(item.LabelUr);
            var view = LetterRules.TypeOf(item.Code, new Dictionary<string, string>(), JsonSerializer.SerializeToElement(item.Attributes), true, Guid.Empty, 1, Catalogue);
            Assert.False(view.NeedsApproval && view.SelfService);
            foreach (var language in LetterRules.Languages)
            {
                var template = Assert.Single(templates, t => t.Code == LetterRules.TemplateCode(item.Code) && t.Language == language);
                Assert.Equal(LetterEvents.OwnerType, template.EntityType);
                Assert.Contains("(", template.Name["en"]!.GetValue<string>(), StringComparison.Ordinal); // marked as a sample
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(template.Body, @"\{\{\s*(?:if\s+)?([a-z_]+\.[a-z_]+)"))
                {
                    Assert.Contains(m.Groups[1].Value, known);
                }
            }
        }
    }

    [Fact]
    public void FR_HRM_DOC_05_the_letter_texts_exist_in_both_languages_for_every_error_and_permission()
    {
        var folder = Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Contracts/Letters/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "letters.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "letters.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(LetterPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        foreach (var key in new[] { LetterErrors.TypeUnknown, LetterErrors.NoTemplate, LetterErrors.WrongStatus, LetterErrors.NeedsApproval, LetterErrors.ReasonRequired, LetterErrors.RenderFailed,
            LetterErrors.SalaryRight, LetterErrors.NoSalary, LetterErrors.SalaryChanged, LetterErrors.ApproverSalaryRight, LetterErrors.TextRequired, LetterErrors.TextTooLong, LetterErrors.TextNotPrinted, LetterErrors.FileGone })
        {
            Assert.True(en.ContainsKey(key), key);
        }
    }

    // ------------------------------------------------------------------ G9 (CR-235): the salary in a letter and the maker's own words

    private static SalaryPart Part(Guid id, string name, int order, string method, decimal? amount = null, decimal? percent = null, Guid[]? of = null, bool statutory = false) =>
        new(id, name, order, method, of ?? [], statutory, amount, percent);

    [Fact]
    public void FR_HRM_DOC_04_G9_A13_the_salary_is_the_fixed_parts_and_the_percentages_of_them_and_a_part_worked_out_each_period_is_only_named()
    {
        var (basic, house, fuel, bonus, night, odd) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var stated = SalaryLetterRules.Of(
        [
            Part(house, "House rent", 2, "percent_of", percent: 45m, of: [basic]),
            Part(basic, "Basic", 1, "fixed", 100_000.50m),
            Part(fuel, "Fuel", 3, "fixed"), // agreed without an amount: known as nothing, so named
            Part(bonus, "Bonus", 4, "formula", 9m),
            Part(night, "Night", 5, "per_hour", 500m), // a rate is not an amount of the period
            Part(odd, "Share of bonus", 6, "percent_of", percent: 10m, of: [basic, bonus]),
        ]);
        Assert.Equal([("Basic", 100_000.50m), ("House rent", 45_000.225m)], stated.Parts);
        Assert.Equal(145_000.725m, stated.Gross);
        Assert.Equal(["Fuel", "Bonus", "Night", "Share of bonus"], stated.Variable);
    }

    [Fact]
    public void FR_HRM_DOC_04_G9_A13_a_circle_a_statutory_part_and_an_arrangement_without_amounts_give_no_salary()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var circle = SalaryLetterRules.Of([Part(a, "A", 1, "percent_of", percent: 10m, of: [b]), Part(b, "B", 2, "percent_of", percent: 10m, of: [a])]);
        Assert.Null(circle.Gross);
        Assert.Equal(["A", "B"], circle.Variable);
        Assert.Null(SalaryLetterRules.Of([Part(a, "A", 1, "fixed", 5m, statutory: true)]).Gross);
        Assert.Null(SalaryLetterRules.Of([]).Gross);
    }

    [Fact]
    public void FR_HRM_DOC_04_G9_a_raise_between_two_currencies_has_no_difference()
    {
        Assert.Equal(20m, SalaryLetterRules.RaiseBy(100m, "PKR", 120m, "PKR"));
        Assert.Null(SalaryLetterRules.RaiseBy(100m, "PKR", 120m, "USD"));
        Assert.Null(SalaryLetterRules.RaiseBy(null, "PKR", 120m, "PKR"));
    }

    [Fact]
    public void FR_HRM_DOC_08_G9_a_type_says_whether_it_states_the_salary_and_one_that_does_not_keeps_no_field_of_it()
    {
        LetterTypeView Type(string attributes) => LetterRules.TypeOf("t", new Dictionary<string, string>(), Attributes(attributes), true, Guid.Empty, 1, Catalogue);
        Assert.Equal(LetterSalaryRules.None, Type("{}").Salary);
        Assert.Equal(LetterSalaryRules.Optional, Type("""{"salary":"optional"}""").Salary);
        Assert.Equal(LetterSalaryRules.Required, Type("""{"salary":"required"}""").Salary);
        Assert.Equal(LetterSalaryRules.None, Type("""{"salary":"whatever"}""").Salary);
        // The settlement's own salary fields: never without them, also when somebody says "none".
        Assert.Equal(LetterSalaryRules.Required, Type("""{"fields":["settlement.net_amount"],"salary":"none"}""").Salary);

        var optional = Type("""{"salary":"optional"}""");
        Assert.DoesNotContain(LetterRules.FieldsOf(optional, false, Catalogue), p => p.StartsWith("salary.", StringComparison.Ordinal));
        Assert.Contains(SalaryLetterCatalog.Gross, LetterRules.FieldsOf(optional, true, Catalogue));
        Assert.All(SalaryLetterCatalog.Fields, f => Assert.Equal(TemplateFieldClasses.Salary, f.FieldClass));

        // What stands beside a figure is no salary: a currency alone does not make a letter one that states it.
        Assert.False(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Currency] = "PKR", [SalaryLetterCatalog.Gross] = null }, Catalogue));
        Assert.True(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Gross] = 1m }, Catalogue));
        Assert.Contains("salary", LetterRules.CheckType(new LetterTypeWrite("a", null, null, null, null, null, null, null, "always"), Catalogue, true).Keys);
    }

    private static readonly string[] MaySayPay = ["offer", "appointment", "increment"];
    private static readonly string[] NeedWords = ["show_cause", "warning"];
    private static readonly string[] OwnAmounts = ["full_final_letter", "settlement_statement"];

    [Fact]
    public void FR_HRM_DOC_04_G9_the_shipped_types_state_the_salary_where_the_gap_list_asks_for_it_and_a_warning_needs_words()
    {
        var items = OptionListSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", OptionListSetup.FileName))).Single(l => l.Code == LetterEvents.TypeList).Items
            .ToDictionary(i => i.Code, i => LetterRules.TypeOf(i.Code, new Dictionary<string, string>(), JsonSerializer.SerializeToElement(i.Attributes), true, Guid.Empty, 1, Catalogue));
        Assert.Equal(LetterSalaryRules.Required, items["salary_certificate"].Salary);
        Assert.All(MaySayPay, c => Assert.Equal(LetterSalaryRules.Optional, items[c].Salary));
        Assert.All(items.Values.Where(i => i.Code != "salary_certificate" && !i.Code.Contains("settlement", StringComparison.Ordinal) && i.Code != "full_final_letter" && !MaySayPay.Contains(i.Code)), i => Assert.Equal(LetterSalaryRules.None, i.Salary));
        // Only these leave nothing to choose on the page: every other kind lists settlement fields too, but no amount of them (found by the browser test).
        Assert.Equal(OwnAmounts, items.Values.Where(i => i.OwnSalaryFields).Select(i => i.Code).Order(StringComparer.Ordinal));
        Assert.Equal(NeedWords, items.Values.Where(i => i.NeedsText).Select(i => i.Code).Order(StringComparer.Ordinal));
        var templates = TemplateSeedSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", TemplateSeedSetup.FileName)));
        foreach (var t in templates.Where(t => t.EntityType == LetterEvents.OwnerType))
        {
            var used = TemplateSandbox.UsedFields(t.Body, Catalogue).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            var type = items[t.Code[LetterEvents.TemplatePrefix.Length..]];
            Assert.Equal(t.Code is not ("letter_settlement_statement" or "letter_full_final_letter"), used.Contains(LetterRules.TextField)); // every letter of HR has room for a sentence
            Assert.Equal(type.Salary != LetterSalaryRules.None, used.Any(p => p.StartsWith("salary.", StringComparison.Ordinal) || p == "settlement.net_amount"));
        }
    }

    [Fact]
    public void FR_HRM_DOC_04_G9_own_words_keep_their_lines_and_lose_control_characters()
    {
        Assert.Equal("First\nSecond", LetterRules.CleanText("  First\r\nSecond\u0007 "));
        Assert.Null(LetterRules.CleanText(" \r\n "));
        Assert.Null(LetterRules.CleanText(null));
    }

    [Fact]
    public void FR_HRM_PRV_09_G9_B82_the_data_protection_document_says_when_positions_are_taken_for_punches_tasks_and_trails()
    {
        var texts = TemplateSeedSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", TemplateSeedSetup.FileName))).Where(t => t.Code == "location_dpia").ToDictionary(t => t.Language, t => t.Body);
        Assert.DoesNotContain("never between punches", texts["en"], StringComparison.Ordinal);
        Assert.DoesNotContain("دو حاضریوں کے درمیان کبھی نہیں", texts["ur"], StringComparison.Ordinal);
        foreach (var word in new[] { "field tasks", "work-time trail", "accepted its notice", "evidence permission" })
        {
            Assert.Contains(word, texts["en"], StringComparison.Ordinal);
        }

        foreach (var word in new[] { "فیلڈ کے کام", "اوقاتِ کار کا راستہ", "نوٹس قبول", "ثبوت کی اجازت" })
        {
            Assert.Contains(word, texts["ur"], StringComparison.Ordinal);
        }
    }
}
