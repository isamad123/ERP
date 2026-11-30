using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Contracts.Forms;

namespace Erp.UnitTests.Forms;

/// <summary>The pure form rules of slice S1.48 (FR-HRM-PRF-03): schema checks, role visibility, answer checks and the weighted score in decimal.</summary>
public sealed partial class FormRulesUnitTests
{
    private static readonly JsonElement Good = JsonDocument.Parse("""
        {
          "scales": [ { "code": "five", "name": { "en": "Five" }, "min": 1, "max": 5 } ],
          "blocks": [
            { "id": "s1", "kind": "section", "label": { "en": "Self" }, "access": ["employee"] },
            { "id": "note", "kind": "long_text", "label": { "en": "Note" }, "mandatory": true },
            { "id": "s2", "kind": "section", "label": { "en": "Manager" }, "access": ["manager", "hr"] },
            { "id": "q", "kind": "competency", "label": { "en": "Quality" }, "scale": "five", "weight": 3, "mandatory": true },
            { "id": "t", "kind": "competency", "label": { "en": "Team" }, "scale": "five", "weight": 1 },
            { "id": "n", "kind": "number", "label": { "en": "Years" }, "min": 0, "max": 40 },
            { "id": "c", "kind": "choice", "label": { "en": "Pick" }, "options": [ { "code": "a", "label": { "en": "A" } }, { "code": "b", "label": { "en": "B" } } ] },
            { "id": "m", "kind": "multi_choice", "label": { "en": "Many" }, "options": [ { "code": "a", "label": { "en": "A" } }, { "code": "b", "label": { "en": "B" } } ] },
            { "id": "y", "kind": "yes_no", "label": { "en": "Ok" } }
          ]
        }
        """).RootElement;

    private static readonly string[] SourceFolders = ["Erp.Hrm.Application/Forms", "Erp.Hrm.Infrastructure/Forms"];

    private static FormSchemaDocument Schema() => FormRules.ParseSchema(Good).Schema!;

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void FR_HRM_PRF_03_a_sound_schema_is_read_and_each_block_inherits_the_access_of_its_section()
    {
        var (schema, issues) = FormRules.ParseSchema(Good);
        Assert.Empty(issues);
        Assert.Equal(["employee"], schema!.Blocks.Single(b => b.Id == "note").Access);
        Assert.Equal(["manager", "hr"], schema.Blocks.Single(b => b.Id == "q").Access);
        Assert.Equal(["note"], FormRules.Visible(schema, ["employee"]).Where(b => b.Kind != FormBlockKinds.Section).Select(b => b.Id));
        Assert.DoesNotContain(FormRules.Visible(schema, ["employee"]), b => b.Id == "q");
    }

    [Theory]
    [InlineData("""{ "blocks": [] }""", FormIssues.NoBlocks)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "rating", "label": { "en": "x" }, "scale": "nope" } ] }""", FormIssues.ScaleUnknown)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "rating", "label": { "en": "x" } } ] }""", FormIssues.ScaleRequired)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "choice", "label": { "en": "x" }, "options": [ { "code": "a", "label": { "en": "A" } } ] } ] }""", FormIssues.OptionsRequired)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "number", "label": { "en": "x" }, "min": 5, "max": 1 } ] }""", FormIssues.RangeInvalid)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "text" } ] }""", FormIssues.LabelRequired)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "script", "label": { "en": "x" } } ] }""", FormIssues.BlockKind)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "section", "label": { "en": "x" }, "access": ["boss"] } ] }""", FormIssues.AccessInvalid)]
    [InlineData("""{ "blocks": [ { "id": "a", "kind": "text", "label": { "en": "x" } }, { "id": "a", "kind": "text", "label": { "en": "y" } } ] }""", FormIssues.BlockIdTaken)]
    [InlineData("""{ "scales": [ { "code": "s", "name": { "en": "S" }, "min": 3, "max": 3 } ], "blocks": [ { "id": "a", "kind": "text", "label": { "en": "x" } } ] }""", FormIssues.ScaleInvalid)]
    public void FR_HRM_PRF_03_a_broken_schema_is_refused_with_its_message_key(string json, string key)
    {
        var (schema, issues) = FormRules.ParseSchema(J(json));
        Assert.Null(schema);
        Assert.Contains(issues, i => i.Key == key);
    }

    [Fact]
    public void FR_HRM_PRF_03_the_weighted_score_is_the_sum_of_rating_times_weight_over_the_weights_in_decimal()
    {
        var schema = Schema();
        // (4 x 3 + 5 x 1) / 4 = 4.25; (2 x 3) / 3 = 2 when only one is rated; (4 x 3 + 3 x 1) / 4 = 3.75.
        Assert.Equal(4.25m, FormRules.Score(schema, ["manager"], J("""{ "q": { "rating": 4 }, "t": { "rating": 5 } }""")));
        Assert.Equal(2m, FormRules.Score(schema, ["manager"], J("""{ "q": { "rating": 2 } }""")));
        Assert.Equal(3.75m, FormRules.Score(schema, ["manager"], J("""{ "q": { "rating": 4 }, "t": { "rating": 3 } }""")));
        Assert.Null(FormRules.Score(schema, ["manager"], J("""{ "note": "x" }""")));
        // A role that cannot see the competencies has no score.
        Assert.Null(FormRules.Score(schema, ["employee"], J("""{ "q": { "rating": 4 } }""")));
    }

    [Fact]
    public void FR_HRM_PRF_03_answers_are_checked_for_type_and_range_always_and_for_mandatory_blocks_on_submit()
    {
        var schema = Schema();
        Assert.Empty(FormRules.CheckAnswers(schema, ["manager"], J("""{ "q": { "rating": 5 }, "n": 40, "c": "a", "m": ["a", "b"], "y": true }"""), submit: true));
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "n": 41 }"""), submit: false), i => i is { Path: "n", Key: FormIssues.OutOfRange });
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "q": { "rating": 0 } }"""), submit: false), i => i is { Path: "q", Key: FormIssues.OutOfRange });
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "c": "z" }"""), submit: false), i => i.Key == FormIssues.NotAnOption);
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "m": ["a", "z"] }"""), submit: false), i => i.Key == FormIssues.NotAnOption);
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "y": "yes" }"""), submit: false), i => i.Key == FormIssues.WrongType);
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "n": "3" }"""), submit: false), i => i.Key == FormIssues.WrongType);
        Assert.Contains(FormRules.CheckAnswers(schema, ["manager"], J("""{ "t": { "rating": 5 } }"""), submit: true), i => i is { Path: "q", Key: FormIssues.Mandatory });
        Assert.DoesNotContain(FormRules.CheckAnswers(schema, ["manager"], J("""{ "t": { "rating": 5 } }"""), submit: false), i => i.Key == FormIssues.Mandatory);
        Assert.Contains(FormRules.CheckAnswers(schema, ["employee"], J("""{ "note": "  " }"""), submit: true), i => i is { Path: "note", Key: FormIssues.Mandatory });
    }

    [Fact]
    public void GHR_02_an_answer_to_a_section_of_another_role_is_refused_and_reading_reduces_answers_to_the_roles_sections()
    {
        var schema = Schema();
        Assert.Contains(FormRules.CheckAnswers(schema, ["employee"], J("""{ "q": { "rating": 5 } }"""), submit: false), i => i is { Path: "q", Key: FormIssues.UnknownBlock });
        var stored = J("""{ "note": "hello", "q": { "rating": 3 } }""");
        Assert.Equal("""{"note":"hello"}""", FormRules.ReduceAnswers(schema, ["employee"], stored).GetRawText());
        Assert.True(FormRules.ReduceAnswers(schema, ["hr"], stored).TryGetProperty("q", out _));
    }

    [Fact]
    public void FR_HRM_PRF_03_every_form_message_and_permission_text_exists_in_both_languages()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Erp.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Forms/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "forms.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "forms.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(FormPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        var sources = SourceFolders.SelectMany(d => Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm", d), "*.cs"));
        var used = sources.SelectMany(f => FormKey().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
    }

    [GeneratedRegex("\"(errors\\.hrm\\.form\\.[a-z_.]+)\"")]
    private static partial Regex FormKey();
}
