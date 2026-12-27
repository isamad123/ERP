using System.Text.Json.Nodes;

namespace Erp.Hrm.Application.Privacy;

/// <summary>
/// The stored plan and outcome of a privacy request say the same whether or not the person has records of a confidential category (S1.93, R-2844). Plans stored before said the number and named the records
/// that held the identity back; every read goes through here (<c>PrivacyPlanConvention</c>), so they answer as a plan made today does. Applying it twice changes nothing.
/// </summary>
public static class PrivacyPlanText
{
    /// <summary>The confidential categories of the HR module (<c>PersonalDataCategory.Confidential</c>; a test compares the two).</summary>
    public static readonly IReadOnlyList<string> Confidential = ["cases"];

    /// <summary>What a stored plan said when an open case held the identity back.</summary>
    private const string CaseOpen = "privacy.refused.case_open";

    public static void Neutral(JsonNode? stored)
    {
        foreach (var subject in (stored?["subjects"] as JsonArray ?? []).OfType<JsonObject>())
        {
            Items(subject["items"]);
            Items(subject["refused"]);
            if (subject["holdings"] is JsonArray holdings)
            {
                foreach (var held in holdings.Where(h => IsConfidential(h?["category"])).ToList())
                {
                    holdings.Remove(held);
                }

                foreach (var category in Confidential)
                {
                    holdings.Add((JsonNode)new JsonObject { ["category"] = category, ["records"] = null });
                }
            }
        }
    }

    private static void Items(JsonNode? items)
    {
        foreach (var item in (items as JsonArray ?? []).OfType<JsonObject>())
        {
            if (IsConfidential(item["category"]))
            {
                item["records"] = null;
            }

            if (Text(item["until"]) is not null || Text(item["reason"]) is CaseOpen or PrivacyRules.KeptRecordsRunning)
            {
                item["reason"] = PrivacyRules.KeptRecordsRunning;
                item["retainUntil"] = null;
                item["until"] = null;
            }
        }
    }

    private static bool IsConfidential(JsonNode? category) => Text(category) is { } code && Confidential.Contains(code);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
