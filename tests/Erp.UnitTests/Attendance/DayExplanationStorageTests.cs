using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>
/// S1.52b (CR-130 c, R-527; FR-HRM-ATT-10): a day's explanation is stored compact and read back as exactly the JSON the engine made, members in PostgreSQL's order; a stored
/// full form (rows written before) is read as it is; anything that would not come back exactly is stored as it is.
/// </summary>
public sealed class DayExplanationStorageTests
{
    private static DayExplanation Late(bool policy = true, string? key = null) => new(
        "late",
        new ExplanationLine(key ?? DayRules.ExplainLate, new Dictionary<string, object> { ["late"] = 22, ["firstIn"] = "09:22", ["start"] = "09:00", ["grace"] = 10 }),
        [
            new ExplanationLine(DayRules.StepRosterDay, new Dictionary<string, object> { ["dayType"] = "hrm.att.value.working" }),
            new ExplanationLine(DayRules.StepShift, new Dictionary<string, object> { ["shift"] = "DAY", ["start"] = "09:00", ["end"] = "18:00" }),
            new ExplanationLine(DayRules.StepPunches, new Dictionary<string, object> { ["count"] = 2, ["firstIn"] = "09:22", ["lastOut"] = "18:00" }),
            new ExplanationLine("hrm.att.penalty.warning", new Dictionary<string, object> { ["minutes"] = 1.5m }),
            new ExplanationLine(DayRules.StepPolicy, new Dictionary<string, object> { ["policy"] = "ATT", ["version"] = 3 }),
        ],
        policy ? new DayPolicyRef(Guid.Parse("01a250d5-fd38-75df-8686-46c9155a6dbb"), "ATT", 3) : null);

    /// <summary>What PostgreSQL gives back for a jsonb value: members ordered by length, then by their bytes (as the database stores them).</summary>
    private static string AsStored(JsonNode node) => JsonSerializer.Serialize(Order(node));

    private static JsonNode? Order(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key.Length).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Order(p.Value?.DeepClone())))),
        JsonArray a => new JsonArray([.. a.Select(i => Order(i?.DeepClone()))]),
        _ => node?.DeepClone(),
    };

    public static TheoryData<string> Cases => ["with policy", "without policy", "summary key not the rule's"];

    [Theory]
    [MemberData(nameof(Cases))]
    public void S152b_R_527_FR_HRM_ATT_10_the_compact_form_is_smaller_and_expands_to_exactly_the_engines_explanation(string name)
    {
        var full = (name switch { "with policy" => Late(), "without policy" => Late(policy: false), _ => Late(key: "hrm.att.explain.present_left_early") }).ToJson();
        var stored = DayExplanationStorage.Compact(JsonSerializer.SerializeToElement(full));
        Assert.Equal(DayExplanationStorage.Version, stored["v"]!.GetValue<int>());
        Assert.True(AsStored(stored).Length < AsStored(full).Length * 0.8, $"{AsStored(stored).Length} of {AsStored(full).Length}");
        var expanded = DayExplanationStorage.Expand(JsonDocument.Parse(AsStored(stored)).RootElement);
        Assert.Equal(AsStored(full), expanded.GetRawText()); // the same members, values and order as the full form read from the database
        Assert.Equal(name == "summary key not the rule's", stored.AsObject().ContainsKey("k"));
    }

    [Fact]
    public void S152b_R_527_a_full_form_is_read_as_it_is_and_anything_that_would_not_come_back_exactly_is_stored_as_it_is()
    {
        var full = JsonDocument.Parse(AsStored(Late().ToJson())).RootElement;
        Assert.Equal(full.GetRawText(), DayExplanationStorage.Expand(full).GetRawText()); // a row written before S1.52b

        foreach (var odd in new[]
        {
            """{"rule":"x","key":"k","params":{},"steps":[],"extra":1}""",
            """{"rule":"x","key":"k","params":{},"steps":[{"key":"a","params":{},"more":true}]}""",
            """{"rule":"x","key":"k","params":[],"steps":[]}""",
            """{"rule":"x","key":"k","params":{},"steps":[{"key":"hrm.att.step.=a","params":{}}]}""",
            """[1,2]""",
        })
        {
            var stored = DayExplanationStorage.Compact(JsonDocument.Parse(odd).RootElement);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(odd), stored), odd);
            Assert.False(DayExplanationStorage.IsCompact(JsonSerializer.SerializeToElement(stored)));
        }

        var compact = DayExplanationStorage.Compact(full);
        Assert.True(JsonNode.DeepEquals(compact, DayExplanationStorage.Compact(JsonSerializer.SerializeToElement(compact)))); // compacting twice changes nothing
    }
}
