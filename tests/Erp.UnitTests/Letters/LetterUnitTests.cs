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
            LetterErrors.SalaryRight, LetterErrors.NoSalary, LetterErrors.SalaryNotPrinted, LetterErrors.OwnLetter, LetterErrors.SettlementAccepted, LetterErrors.SalaryChanged, LetterErrors.ApproverSalaryRight, LetterErrors.TextRequired, LetterErrors.TextTooLong, LetterErrors.TextNotPrinted, LetterErrors.FileGone })
        {
            Assert.True(en.ContainsKey(key), key);
        }
    }

    // ------------------------------------------------------------------ G9 (CR-235): the salary in a letter and the maker's own words

    private static SalaryPart Part(Guid id, string name, int order, string method, decimal? amount = null, decimal? percent = null, Guid[]? of = null, bool statutory = false, bool earning = true) =>
        new(id, name, name, earning, order, order, method, of ?? [], statutory, amount, percent);

    [Fact]
    public void FR_HRM_DOC_04_G9_A13_R3519_the_salary_is_the_fixed_parts_and_the_percentages_of_them_and_a_part_worked_out_each_period_is_only_named()
    {
        var (basic, house, fuel, bonus, night, odd, hand) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var stated = SalaryLetterRules.Of(
        [
            Part(house, "House rent", 2, "percent_of", percent: 45m, of: [basic]),
            Part(basic, "Basic", 1, "fixed", 100_000.50m),
            Part(fuel, "Fuel", 3, "fixed"), // agreed without an amount: the person does not get it, so it is neither counted nor named
            Part(bonus, "Bonus", 4, "formula", 9m),
            Part(night, "Night", 5, "per_hour", 500m), // a rate is not an amount of the period
            Part(odd, "Share of bonus", 6, "percent_of", percent: 10m, of: [basic, bonus]),
            Part(hand, "By hand", 7, "manual"),
        ], 2, MidpointRounding.AwayFromZero);
        Assert.Equal([("Basic", 100_000.50m), ("House rent", 45_000.23m)], stated.Parts);
        Assert.Equal(145_000.73m, stated.Gross);
        Assert.Equal(["Bonus", "Night", "Share of bonus", "By hand"], stated.Variable);
    }

    [Fact]
    public void FR_HRM_DOC_04_G9_A13_a_circle_a_statutory_part_and_an_arrangement_without_amounts_give_no_salary()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var circle = SalaryLetterRules.Of([Part(a, "A", 1, "percent_of", percent: 10m, of: [b]), Part(b, "B", 2, "percent_of", percent: 10m, of: [a])], 2, MidpointRounding.AwayFromZero);
        Assert.Null(circle.Gross);
        Assert.Empty(circle.Variable); // the engine takes a base that comes later as nothing
        Assert.Null(SalaryLetterRules.Of([Part(a, "A", 1, "fixed", 5m, statutory: true)], 2, MidpointRounding.AwayFromZero).Gross);
        Assert.Null(SalaryLetterRules.Of([], 2, MidpointRounding.AwayFromZero).Gross);
    }

    /// <summary>R-3519: the letter against the payroll engine itself, for the same arrangement over a whole period.</summary>
    [Fact]
    public void FR_HRM_DOC_04_R3519_the_letter_states_what_the_payroll_engine_pays_for_the_same_arrangement()
    {
        var (basic, car, house, dues, late, early, blank, hand, share) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        SalaryPart[] parts =
        [
            Part(basic, "BASIC", 1, "fixed", 100_000m),
            Part(car, "CAR", 2, "fixed"), // optional and not given
            Part(house, "HOUSE", 3, "percent_of", percent: 45m, of: [basic, car]),
            Part(dues, "DUES", 4, "fixed", 1_000m, earning: false),
            Part(late, "OF-DUES", 5, "percent_of", percent: 50m, of: [dues]), // a deduction may be a base
            Part(early, "OF-LATER", 6, "percent_of", percent: 10m, of: [share]), // its base comes later: nothing
            Part(blank, "BLANK", 7, "percent_of", of: [basic]), // no percentage agreed
            Part(hand, "HAND", 8, "manual"),
            Part(share, "SHARE", 9, "percent_of", percent: 33.33m, of: [basic, hand, Guid.NewGuid()]), // an amount entered by hand and a part that is not there count as nothing
        ];
        var paid = Paid(parts, 2, PayRounding.HalfAwayFromZero);
        var stated = SalaryLetterRules.Of(parts, 2, MidpointRounding.AwayFromZero);
        Assert.Equal(178_830m, stated.Gross); // by hand: 100,000 + 45,000 + 500 + 33,330
        Assert.Equal(paid.Gross, stated.Gross);
        Assert.Equal(paid.Lines.Where(l => l.Kind == "earning" && l.Amount != 0m).Select(l => (l.Code, l.Amount)), stated.Parts.Select(p => (p.Name, p.Amount)));
        Assert.Equal(["HAND"], stated.Variable);
    }

    /// <summary>R-3519: the total is what is printed under it and what is paid, to the smallest coin of the currency.</summary>
    [Theory]
    [InlineData(2, PayRounding.HalfAwayFromZero, "166668.44")] // 100,001.10 and twice 33,333.6667, each rounded
    [InlineData(0, PayRounding.HalfAwayFromZero, "166669")]
    [InlineData(2, PayRounding.HalfEven, "166668.44")]
    public void FR_HRM_DOC_04_R3519_each_part_is_rounded_as_payroll_rounds_it_before_the_parts_are_added_up(int decimals, string mode, string gross)
    {
        var (basic, one, two) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        SalaryPart[] parts = [Part(basic, "BASIC", 1, "fixed", 100_001.10m), Part(one, "ONE", 2, "percent_of", percent: 33.3333m, of: [basic]), Part(two, "TWO", 3, "percent_of", percent: 33.3333m, of: [basic])];
        var stated = SalaryLetterRules.Of(parts, decimals, PayRounding.Mode(mode));
        Assert.Equal(decimal.Parse(gross, System.Globalization.CultureInfo.InvariantCulture), stated.Gross);
        Assert.Equal(stated.Gross, stated.Parts.Sum(p => p.Amount));
        Assert.Equal(Paid(parts, decimals, mode).Gross, stated.Gross);
    }

    /// <summary>What the payroll engine pays for the arrangement over a whole period.</summary>
    private static PayCalculation Paid(SalaryPart[] parts, int decimals, string rounding)
    {
        var from = new DateOnly(2026, 1, 1);
        var structure = Guid.NewGuid();
        var employment = Guid.NewGuid();
        var (start, end) = (new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));
        var paid = PayEngine.Calculate(new PaySnapshot(
            PayEngine.Version,
            new SnapshotRun(Guid.NewGuid(), "regular", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2026, 7, start, end, "PKR", decimals, rounding),
            new SnapshotEmployment(employment, "permanent", from, null, [new DateRange(start, end)]),
            [],
            new SnapshotDays(true, []),
            [new SnapshotCompensation(Guid.NewGuid(), structure, from, null, "PKR", [.. parts.Select(p => new SnapshotCompensationLine(p.ComponentId, p.Amount, p.Percent, null))])],
            [.. parts.Select(p => new SnapshotStructureRow(Guid.NewGuid(), structure, p.ComponentId, p.Evaluation, null, null, false, "PKR", from, null))],
            [.. parts.Select(p => new SnapshotComponent(p.ComponentId, p.Code, p.IsEarning ? "earning" : "deduction", p.Order,
                [new SnapshotVersion(Guid.NewGuid(), from, null, p.Method, null, p.Bases, null, "none", null, null, new Dictionary<string, bool>(), "regular")]))],
            [], [], [], new Dictionary<string, JsonElement>()), []);
        Assert.True(paid.Complete, string.Join(", ", paid.Problems.Select(p => p.Key)));
        return paid;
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
        Assert.DoesNotContain(LetterRules.FieldsOf(optional, false, Catalogue, [SalaryLetterCatalog.Gross]), p => p.StartsWith("salary.", StringComparison.Ordinal));
        // Of the salary only what the text prints (R-3523).
        Assert.Equal([SalaryLetterCatalog.Gross], LetterRules.FieldsOf(optional, true, Catalogue, [SalaryLetterCatalog.Gross, "employee.full_name"]).Where(p => p.StartsWith("salary.", StringComparison.Ordinal)));
        Assert.All(SalaryLetterCatalog.Fields, f => Assert.Equal(TemplateFieldClasses.Salary, f.FieldClass));

        // What stands beside a figure is no salary: a currency alone does not make a letter one that states it.
        Assert.False(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Currency] = "PKR", [SalaryLetterCatalog.Gross] = null }, Catalogue));
        Assert.True(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Gross] = 1m }, Catalogue));
        // The parts with their amounts are the salary too, without a total (R-3522); an empty list is none.
        Assert.True(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Parts] = new List<Dictionary<string, object?>> { new() { [SalaryLetterCatalog.PartAmount] = 1m } } }, Catalogue));
        Assert.False(LetterRules.StatesSalary(new Dictionary<string, object?> { [SalaryLetterCatalog.Parts] = new List<Dictionary<string, object?>>() }, Catalogue));

        // Whose text must print it: a type that must state the salary of payroll, not the settlement's two.
        Assert.True(LetterRules.MustPrintSalary(Type("""{"salary":"required"}"""), Catalogue));
        Assert.True(LetterRules.MustPrintSalary(Type("""{"fields":["salary.gross"]}"""), Catalogue));
        Assert.False(LetterRules.MustPrintSalary(Type("""{"fields":["settlement.net_amount"]}"""), Catalogue));
        Assert.False(LetterRules.MustPrintSalary(optional, Catalogue));
        Assert.Contains("salary", LetterRules.CheckType(new LetterTypeWrite("a", null, null, null, null, null, null, null, "always"), Catalogue, true).Keys);
    }

    [Theory]
    [InlineData("<p>{{ employee.full_name }}, see the attached slip</p>", false)]
    [InlineData("<p>{{ salary.currency }} from {{ salary.from }}</p>", false)]
    [InlineData("<p>{{ for p in salary.parts }}{{ p.pay_name }}{{ end }}</p>", false)]
    [InlineData("<p>{{ for p in salary.parts }}{{ p.pay_amount }}{{ end }}</p>", true)]
    [InlineData("<p>{{ salary.gross }}</p>", true)]
    [InlineData("<p>{{ s = salary }}{{ s.gross }}</p>", true)]
    public void FR_HRM_DOC_04_R3522_a_text_states_the_salary_when_it_prints_a_figure_of_it_under_whatever_name(string body, bool prints) =>
        Assert.Equal(prints, LetterRules.PrintsSalary([.. TemplateSandbox.UsedFields(body, Catalogue).Select(f => f.Path)], Catalogue));

    [Fact]
    public void FR_HRM_DOC_08_R3523_a_letter_shows_what_it_prints_and_a_coming_raise_only_where_the_letter_tells_of_one()
    {
        var day = new DateOnly(2026, 12, 20);
        System.Text.Json.Nodes.JsonObject Shown(string from, string[]? printed, bool tells)
        {
            var data = System.Text.Json.Nodes.JsonNode.Parse("""{"employee":{"full_name":"A"},"salary":{"gross":1,"currency":"PKR","parts":[{"pay_name":"B","pay_amount":1}],"raise_gross":2,"raise_from":"FROM","previous_gross":1}}""".Replace("FROM", from, StringComparison.Ordinal))!.AsObject();
            LetterRules.Show(data, printed, tells, day);
            Assert.NotNull(data["employee"]);
            return data["salary"]!.AsObject();
        }

        static string Names(System.Text.Json.Nodes.JsonObject o) => string.Join(',', o.Select(p => p.Key));
        Assert.Equal("gross,parts", Names(Shown("2026-12-01", ["salary.gross", "salary.parts[].pay_amount"], false)));
        Assert.Equal("gross,currency,parts", Names(Shown("2027-01-01", null, false)));
        Assert.Equal("gross,currency,parts,raise_gross,raise_from,previous_gross", Names(Shown("2027-01-01", null, true)));
        Assert.Equal("gross,currency,parts,raise_gross,raise_from,previous_gross", Names(Shown("2026-12-20", null, false)));
        Assert.True(LetterRules.TellsComingRaise("increment", null));
        Assert.True(LetterRules.TellsComingRaise("yearly_review", ["salary_revision"]));
        Assert.False(LetterRules.TellsComingRaise("salary_certificate", []));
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

    /// <summary>G29 (R-3938): what each part of an arrangement comes to, for the letters and for the report of allowances: 45 percent of 100,001 are 45,000.45, a share of an unknown part is unknown, and a statutory part never has a figure.</summary>
    [Fact]
    public void G29_FR_HRM_CMP_03_the_value_of_each_part_of_a_salary_is_worked_out_in_the_order_of_the_structure()
    {
        var (basic, house, shift, bonus, tax, spot) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        SalaryPart Of(Guid id, int place, string method, decimal? amount = null, decimal? percent = null, Guid[]? of = null, bool statutory = false) => new(id, "P" + place, "Part", true, place, place, method, of ?? [], statutory, amount, percent);
        var values = SalaryLetterRules.Values([Of(bonus, 4, "percent_of", percent: 10m, of: [shift]), Of(house, 2, "percent_of", percent: 45m, of: [basic]), Of(basic, 1, "fixed", 100_001m), Of(shift, 3, "formula"), Of(tax, 5, "fixed", 9m, statutory: true), Of(spot, 6, "manual")]);
        Assert.Equal((100_001m, 45_000.45m, 0m), (values[basic], values[house], values[spot]));
        Assert.All(new[] { shift, bonus, tax }, id => Assert.Null(values[id]));
    }
}
