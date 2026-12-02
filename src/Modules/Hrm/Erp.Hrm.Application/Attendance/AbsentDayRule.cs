using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// Whether absent days are unpaid (slice S1.54 part b, gap G1; CR-126 S1.54b detail; FR-HRM-PAY-07, FR-HRM-ATT-09), the optional <c>absentDays</c> parameter of the
/// <c>attendance</c> policy: <c>unpaid</c> (off unless the customer turns it on: absent days are not unpaid by default, product owner ruling 2026-12-02), <c>from</c>
/// (the first day that counts; a day before it is never unpaid, and the policy writer refuses a date inside a pay period whose run is locked or later, so a closed
/// period never changes), <c>divisor</c> (the days one month's wage is divided by: the customer's value, no product number, open for the accountant, R-487) and
/// <c>kinds</c> (which absences count; the ruling allows only <c>no_punch</c>: a day with no punch and no approved leave or duty). Payroll reads the counted days as
/// the named input <c>unpaid_absent_days</c> with the divisor as <c>absent_day_divisor</c>; a deduction component's formula turns them into money, and the payroll
/// officer approves each month's deductions in the run's review (<c>absent_deduction</c> flag), never automatically.
/// </summary>
public sealed record AbsentDayRule(bool Unpaid, DateOnly? From, decimal? Divisor, IReadOnlyList<string> Kinds)
{
    public const string Property = "absentDays";

    /// <summary>A day with no punch at all and no approved leave or duty on it (the only kind the ruling of 2026-12-02 allows).</summary>
    public const string NoPunch = "no_punch";

    /// <summary>The kinds a policy may list (closed list; another kind needs a ruling, R-487).</summary>
    public static IReadOnlyList<string> KindsAllowed { get; } = [NoPunch];

    /// <summary>The rule of a policy's parameters, or null when the policy has none (absent days are then never unpaid).</summary>
    public static AbsentDayRule? Read(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(Property, out var r) || r.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var unpaid = r.TryGetProperty("unpaid", out var u) && u.ValueKind == JsonValueKind.True;
        DateOnly? from = r.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String
                         && DateOnly.TryParseExact(f.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        decimal? divisor = r.TryGetProperty("divisor", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? n : null;
        var kinds = r.TryGetProperty("kinds", out var k) && k.ValueKind == JsonValueKind.Array
            ? k.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Distinct(StringComparer.Ordinal).ToList()
            : [];
        return new AbsentDayRule(unpaid, from, divisor, kinds);
    }

    /// <summary>What the schema cannot say: an unpaid rule needs its start date, its divisor and at least one kind. Field paths are dotted like the other checks.</summary>
    public static IEnumerable<(string Field, string Key)> Check(JsonElement p)
    {
        if (Read(p) is not { Unpaid: true } rule)
        {
            yield break;
        }

        if (rule.From is null)
        {
            yield return (Property + ".from", AttendancePolicy.AbsentFromRequired);
        }

        if (rule.Divisor is not > 0m)
        {
            yield return (Property + ".divisor", AttendancePolicy.AbsentDivisorRequired);
        }

        if (rule.Kinds.Count == 0)
        {
            yield return (Property + ".kinds", AttendancePolicy.AbsentKindsRequired);
        }
    }

    /// <summary>
    /// Whether two versions' rules make the same days unpaid at the same price (review S1.54b finding 2): both inactive (or absent), or both active with the same start,
    /// divisor and kinds.
    /// </summary>
    public static bool SameEffect(AbsentDayRule? a, AbsentDayRule? b)
    {
        var on = a is { Active: true };
        if (on != b is { Active: true })
        {
            return false;
        }

        return !on || (a!.From == b!.From && a.Divisor == b.Divisor && a.Kinds.Order(StringComparer.Ordinal).SequenceEqual(b.Kinds.Order(StringComparer.Ordinal), StringComparer.Ordinal));
    }

    /// <summary>Whether the rule is complete enough to make a day unpaid (an incomplete one never does).</summary>
    public bool Active => Unpaid && From is not null && Divisor is > 0m && Kinds.Count > 0;

    /// <summary>
    /// Whether a processed day is an unpaid absent day under this rule: the rule is on, the day is on or after its start, the day's result is an absence of a kind
    /// the rule lists. <c>no_punch</c>: the result is <c>absent</c>, the day has no first or last punch and no approved leave or duty request on it.
    /// </summary>
    public bool Counts(DateOnly date, string result, bool anyPunch, bool leaveOrDuty) =>
        Active && date >= From!.Value && result == DayResults.Absent && Kinds.Contains(NoPunch, StringComparer.Ordinal) && !anyPunch && !leaveOrDuty;
}
