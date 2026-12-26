using System.Text.Json;
using System.Text.Json.Nodes;

namespace Erp.Kernel.Contracts.Audit;

/// <summary>One difference between a draft and the version in force: where it is, what is in force (null: new) and what the draft says (null: gone).</summary>
public sealed record VersionChange(string Path, string? Before, string? After);

/// <summary>
/// What publishing a draft changes (FR-ADM-NAV-04, FR-ADM-NAV-07, R-2082): shown before it is published and stored in the change log with it. <see cref="Against"/> is the version in force, or null for a first one;
/// <see cref="More"/> says that there are more differences than are listed.
/// </summary>
public sealed record VersionChangeSummary(int? Against, IReadOnlyList<VersionChange> Changes, bool More);

/// <summary>The pure comparison of two versions of a set-up object: approval routes and policies as data, templates as text.</summary>
public static class VersionChanges
{
    public const int Most = 200;
    private const int LongestValue = 500;

    /// <summary>The differing values by their path. The entries of a list are matched by their <c>key</c> when they have one, else by their place, so a step that moved is not shown as another step.</summary>
    public static VersionChangeSummary Of(int? against, JsonNode? before, JsonNode? after)
    {
        var list = new List<VersionChange>();
        Compare(string.Empty, before, after, list);
        return Summary(against, list);
    }

    /// <summary>The differing lines of a text: lines gone and lines new, in the order of the text.</summary>
    public static VersionChangeSummary OfText(int? against, string? before, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        var (a, b) = (Lines(before), Lines(after));
        int start = 0, endA = a.Length, endB = b.Length;
        while (start < endA && start < endB && a[start] == b[start])
        {
            start++;
        }

        while (endA > start && endB > start && a[endA - 1] == b[endB - 1])
        {
            endA--;
            endB--;
        }

        // The longest common lines of what is left; a very long rest is listed whole, never compared at a cost that grows with its square.
        var (n, m) = (endA - start, endB - start);
        var list = new List<VersionChange>();
        var common = new int[n + 1, (long)n * m <= 4_000_000 ? m + 1 : 1];
        var compared = common.GetLength(1) == m + 1;
        for (var i = n - 1; compared && i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                common[i, j] = a[start + i] == b[start + j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        for (int i = 0, j = 0; (i < n || j < m) && list.Count <= Most;)
        {
            if (compared && i < n && j < m && a[start + i] == b[start + j])
            {
                i++;
                j++;
            }
            else if (i < n && (j >= m || !compared || common[i + 1, j] >= common[i, j + 1]))
            {
                list.Add(new VersionChange($"line {start + i + 1}", Short(a[start + i]), null));
                i++;
            }
            else
            {
                list.Add(new VersionChange($"line {start + j + 1}", null, Short(b[start + j])));
                j++;
            }
        }

        return Summary(against, list);
    }

    private static VersionChangeSummary Summary(int? against, List<VersionChange> list) => new(against, list.Count > Most ? list.GetRange(0, Most) : list, list.Count > Most);

    private static string[] Lines(string? text) => string.IsNullOrEmpty(text) ? [] : text.ReplaceLineEndings("\n").Split('\n');

    private static void Compare(string path, JsonNode? before, JsonNode? after, List<VersionChange> list)
    {
        if (list.Count > Most || JsonNode.DeepEquals(before, after))
        {
            return;
        }

        if (before is null or JsonObject && after is null or JsonObject && !(before is null && after is null))
        {
            var (x, y) = (before as JsonObject, after as JsonObject);
            foreach (var name in (x ?? []).Select(p => p.Key).Union((y ?? []).Select(p => p.Key), StringComparer.Ordinal))
            {
                Compare(path.Length == 0 ? name : path + "." + name, x?[name], y?[name], list);
            }

            Emptied(path, before, x?.Count, after, y?.Count, "{}", "{…}", list);
        }
        else if (before is null or JsonArray && after is null or JsonArray && IsStructured(before as JsonArray, after as JsonArray))
        {
            var (x, y) = (Named(before as JsonArray), Named(after as JsonArray));
            foreach (var name in x.Keys.Union(y.Keys, StringComparer.Ordinal))
            {
                Compare($"{path}[{name}]", x.GetValueOrDefault(name), y.GetValueOrDefault(name), list);
            }

            if (!x.Keys.Where(y.ContainsKey).SequenceEqual(y.Keys.Where(x.ContainsKey), StringComparer.Ordinal))
            {
                list.Add(new VersionChange(path, string.Join(", ", x.Keys), string.Join(", ", y.Keys))); // the order counts: it is the order of the steps
            }

            Emptied(path, before, x.Count, after, y.Count, "[]", "[…]", list);
        }
        else
        {
            list.Add(new VersionChange(path, Text(before), Text(after)));
        }
    }

    /// <summary>
    /// A part without values is a value of its own: in a leave policy <c>"encashment": {}</c> means "yes, without a limit" and a missing one means "no" (review S1.74d2 M1). So it is listed when it comes, goes, is
    /// emptied or is filled; the values inside are listed as well.
    /// </summary>
    private static void Emptied(string path, JsonNode? before, int? countBefore, JsonNode? after, int? countAfter, string empty, string filled, List<VersionChange> list)
    {
        if (path.Length > 0 && ((before is not null && countBefore == 0) || (after is not null && countAfter == 0)))
        {
            list.Add(new VersionChange(path, before is null ? null : countBefore == 0 ? empty : filled, after is null ? null : countAfter == 0 ? empty : filled));
        }
    }

    private static bool IsStructured(JsonArray? before, JsonArray? after) => (before?.Count ?? 0) + (after?.Count ?? 0) > 0 && (before ?? []).Concat(after ?? []).All(i => i is JsonObject);

    private static Dictionary<string, JsonNode?> Named(JsonArray? array)
    {
        var named = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        for (var i = 0; i < (array?.Count ?? 0); i++)
        {
            var key = array![i] is JsonObject o && o["key"] is JsonValue v && v.TryGetValue<string>(out var text) && !named.ContainsKey(text) ? text : (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            named[named.ContainsKey(key) ? $"{key}#{i + 1}" : key] = array[i];
        }

        return named;
    }

    private static string? Text(JsonNode? node) => node is null ? null : Short(node is JsonValue v && v.TryGetValue<string>(out var text) ? text : node.ToJsonString(JsonSerializerOptions.Web));

    private static string Short(string text) => text.Length <= LongestValue ? text : text[..LongestValue] + "…";
}
