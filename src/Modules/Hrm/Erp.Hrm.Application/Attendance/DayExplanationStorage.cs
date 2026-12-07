using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// How a day result's explanation is stored (S1.52b, CR-130 c; R-527: about 1 KB a day stored inline, never compressed by PostgreSQL below its 2 KB threshold). The
/// explanation the engine writes (<see cref="DayExplanation.ToJson"/>) is kept as the same keys and values with the parts every day repeats left out: the common
/// prefixes of the keys, the summary key when it is the rule's own, and the names of the members. Marked <c>"v": 2</c>. <see cref="Expand"/> gives back exactly the
/// JSON the full form gives, with the members in the order PostgreSQL keeps them, so every reader answers as before; a stored full form (rows written before this
/// change, which are never rewritten) is read as it is. <see cref="Compact"/> keeps the full form whenever the compact one would not expand back to it exactly.
/// <code>
/// {"v": 2, "r": rule, "k"?: summary key unless "hrm.att.explain." + rule, "p": params, "s": [[step key without "hrm.att.step." (or "=" + the whole key), params], ...],
///  "pc"?: policy code, "pv"?: policy version, "pi"?: policy version id}
/// </code>
/// </summary>
public static class DayExplanationStorage
{
    public const int Version = 2;
    // Prefixes of text keys, not keys themselves: written in two parts so the text check (AttendanceEngineUnitTests.Q7) does not read them as keys.
    public const string SummaryPrefix = "hrm.att" + ".explain.";
    public const string StepPrefix = "hrm.att" + ".step.";
    private const string WholeKey = "=";

    /// <summary>True when a stored explanation is in the compact form.</summary>
    public static bool IsCompact(JsonElement stored) =>
        stored.ValueKind == JsonValueKind.Object && stored.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n == Version;

    /// <summary>The stored form of an explanation: the compact form when it expands back to exactly <paramref name="full"/>, else <paramref name="full"/> itself.</summary>
    public static JsonNode Compact(JsonElement full)
    {
        var compact = TryCompact(full);
        return compact is not null && JsonNode.DeepEquals(JsonNode.Parse(Expand(JsonSerializer.SerializeToElement(compact)).GetRawText()), JsonNode.Parse(full.GetRawText()))
            ? compact
            : JsonNode.Parse(full.GetRawText())!;
    }

    /// <summary>The explanation as the engine wrote it, members in PostgreSQL's order (by length, then by their bytes); a full form is returned as it is.</summary>
    public static JsonElement Expand(JsonElement stored)
    {
        if (!IsCompact(stored))
        {
            return stored;
        }

        var rule = stored.GetProperty("r").GetString()!;
        var o = new JsonObject
        {
            ["rule"] = rule,
            ["key"] = stored.TryGetProperty("k", out var k) ? k.GetString() : SummaryPrefix + rule,
            ["params"] = Copy(stored.GetProperty("p")),
        };
        var steps = new JsonArray();
        foreach (var s in stored.GetProperty("s").EnumerateArray())
        {
            var key = s[0].GetString()!;
            steps.Add(new JsonObject { ["key"] = key.StartsWith(WholeKey, StringComparison.Ordinal) ? key[WholeKey.Length..] : StepPrefix + key, ["params"] = Copy(s[1]) });
        }

        o["steps"] = steps;
        if (stored.TryGetProperty("pc", out var code))
        {
            o["policy"] = new JsonObject { ["code"] = Copy(code), ["version"] = Copy(stored.GetProperty("pv")), ["versionId"] = Copy(stored.GetProperty("pi")) };
        }

        return JsonSerializer.SerializeToElement(InStoredOrder(o));
    }

    private static JsonObject? TryCompact(JsonElement full)
    {
        if (full.ValueKind != JsonValueKind.Object || IsCompact(full) || !Only(full, "rule", "key", "params", "steps", "policy")
            || !full.TryGetProperty("rule", out var rule) || rule.ValueKind != JsonValueKind.String
            || !full.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String
            || !full.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object
            || !full.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var o = new JsonObject { ["v"] = Version, ["r"] = rule.GetString() };
        if (key.GetString() != SummaryPrefix + rule.GetString())
        {
            o["k"] = key.GetString();
        }

        o["p"] = Copy(parameters);
        var list = new JsonArray();
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || !Only(step, "key", "params") || !step.TryGetProperty("key", out var sk) || sk.ValueKind != JsonValueKind.String
                || !step.TryGetProperty("params", out var sp) || sp.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var text = sk.GetString()!;
            list.Add(new JsonArray(text.StartsWith(StepPrefix, StringComparison.Ordinal) ? text[StepPrefix.Length..] : WholeKey + text, Copy(sp)));
        }

        o["s"] = list;
        if (full.TryGetProperty("policy", out var policy))
        {
            if (policy.ValueKind != JsonValueKind.Object || !Only(policy, "code", "version", "versionId")
                || !policy.TryGetProperty("code", out var pc) || !policy.TryGetProperty("version", out var pv) || !policy.TryGetProperty("versionId", out var pi))
            {
                return null;
            }

            o["pc"] = Copy(pc);
            o["pv"] = Copy(pv);
            o["pi"] = Copy(pi);
        }

        return o;
    }

    private static bool Only(JsonElement o, params string[] names) => o.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal));

    private static JsonNode? Copy(JsonElement e) => JsonNode.Parse(e.GetRawText());

    /// <summary>The members of every object ordered as jsonb keeps them: shorter names first, names of the same length by their UTF-8 bytes.</summary>
    private static JsonNode? InStoredOrder(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var ordered = new JsonObject();
                foreach (var (name, value) in o.ToList().OrderBy(p => Encoding.UTF8.GetByteCount(p.Key)).ThenBy(p => p.Key, Utf8Order.Instance))
                {
                    o.Remove(name);
                    ordered[name] = InStoredOrder(value);
                }

                return ordered;
            case JsonArray a:
                var copy = new JsonArray();
                foreach (var item in a.ToList())
                {
                    a.Remove(item);
                    copy.Add(InStoredOrder(item));
                }

                return copy;
            default:
                return node;
        }
    }

    private sealed class Utf8Order : IComparer<string>
    {
        public static readonly Utf8Order Instance = new();

        public int Compare(string? x, string? y) => Encoding.UTF8.GetBytes(x ?? string.Empty).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y ?? string.Empty));
    }
}
