using System.Text.Json;
using System.Text.RegularExpressions;

namespace Erp.Hrm.Application.Positions;

/// <summary>One competency of a job: a code the customer chose and an optional level text (slice S1.73a, FR-HRM-POS-07, R-960). No competency library is built.</summary>
public sealed record JobCompetency(string? Code, string? Level);

/// <summary>
/// Pure rules of the job catalogue (slice S1.73a instalment 2, FR-HRM-POS-07, R-960): the lengths of the texts, the shape of a competency list and which fields a new
/// version changes. A competency is a free code of the customer's own (letters, digits, dot, dash, underscore, at most 40 characters); nothing about a code or a level
/// is built in.
/// </summary>
public static partial class JobRules
{
    public const int CodeLength = 40;
    public const int TitleLength = 200;
    public const int TextLength = 8000;
    public const int LevelLength = 40;
    public const int MaxCompetencies = 60;

    public const string Active = "active";
    public const string Retired = "retired";

    public const string Required = "errors.hrm.field.required";
    public const string TooLong = "errors.hrm.field.too_long";
    public const string BadCompetencyCode = "errors.hrm.job.competency_code";
    public const string DuplicateCompetency = "errors.hrm.job.competency_duplicate";
    public const string TooManyCompetencies = "errors.hrm.job.competency_too_many";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex CodePattern();

    /// <summary>Checks a competency list and returns the cleaned list (trimmed codes, empty levels as null), or the field errors.</summary>
    public static (IReadOnlyList<JobCompetency>? Clean, string? Error) CheckCompetencies(IReadOnlyList<JobCompetency>? list)
    {
        if (list is null)
        {
            return ([], null);
        }

        if (list.Count > MaxCompetencies)
        {
            return (null, TooManyCompetencies);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<JobCompetency>(list.Count);
        foreach (var item in list)
        {
            var code = item?.Code?.Trim();
            if (string.IsNullOrEmpty(code) || code.Length > CodeLength || !CodePattern().IsMatch(code))
            {
                return (null, BadCompetencyCode);
            }

            if (!seen.Add(code))
            {
                return (null, DuplicateCompetency);
            }

            var level = item!.Level?.Trim();
            if (level is { Length: > LevelLength })
            {
                return (null, TooLong);
            }

            clean.Add(new JobCompetency(code, string.IsNullOrEmpty(level) ? null : level));
        }

        return (clean, null);
    }

    /// <summary>The competencies as the JSON array stored in <c>hrm.job_versions.competencies</c>.</summary>
    public static JsonDocument ToJson(IReadOnlyList<JobCompetency> list) =>
        JsonSerializer.SerializeToDocument(list.Select(c => new { code = c.Code, level = c.Level }));

    /// <summary>Reads the stored array back (an unreadable value gives an empty list).</summary>
    public static IReadOnlyList<JobCompetency> FromJson(JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. doc.RootElement.EnumerateArray().Select(e => new JobCompetency(
            e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
            e.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null))];
    }

    /// <summary>True when two lists name the same codes at the same levels in the same order.</summary>
    public static bool SameCompetencies(IReadOnlyList<JobCompetency> a, IReadOnlyList<JobCompetency> b) =>
        a.Count == b.Count && a.Zip(b).All(p => string.Equals(p.First.Code, p.Second.Code, StringComparison.OrdinalIgnoreCase) && string.Equals(p.First.Level, p.Second.Level, StringComparison.Ordinal));
}
