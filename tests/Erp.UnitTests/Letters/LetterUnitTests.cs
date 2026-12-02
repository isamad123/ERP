using System.Text.Json;
using Erp.Hrm.Application.Letters;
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
        var known = LetterRules.StandardFields.Concat(Erp.Hrm.Application.Payroll.SettlementLetterCatalog.Fields).Select(f => f.Path).Append("letter.number").ToHashSet(StringComparer.Ordinal);
        foreach (var item in list.Items)
        {
            Assert.NotNull(item.LabelUr);
            var view = LetterRules.TypeOf(item.Code, new Dictionary<string, string>(), JsonSerializer.SerializeToElement(item.Attributes), true, Guid.Empty, 1, [.. LetterRules.StandardFields, .. Erp.Hrm.Application.Payroll.SettlementLetterCatalog.Fields]);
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
        foreach (var key in new[] { LetterErrors.TypeUnknown, LetterErrors.NoTemplate, LetterErrors.WrongStatus, LetterErrors.NeedsApproval, LetterErrors.ReasonRequired, LetterErrors.RenderFailed })
        {
            Assert.True(en.ContainsKey(key), key);
        }
    }
}
