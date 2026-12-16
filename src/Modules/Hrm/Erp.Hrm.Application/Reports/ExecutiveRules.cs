using System.Globalization;

namespace Erp.Hrm.Application.Reports;

/// <summary>The levels an executive indicator drills to (slice S1.69c item 13; FR-HRM-WSP-28): departments, locations, regions and, only where authorised, individuals.</summary>
public static class ExecutiveLevels
{
    public const string Department = "department";
    public const string Location = "location";
    public const string Region = "region";
    public const string Individual = "individual";

    /// <summary>The aggregated levels, in the order a screen offers them.</summary>
    public static IReadOnlyList<string> Aggregated { get; } = [Department, Location, Region];

    public static IReadOnlyList<string> All { get; } = [Department, Location, Region, Individual];
}

/// <summary>
/// One figure of the executive dashboard before the privacy rules: who it is about (an employment, or a weight of people already counted in the database), where they are (unit and location)
/// and the measured values. A fact with an employment counts that person once however many facts name them; a fact without one carries the number of people it stands for.
/// </summary>
public sealed record ExecutiveFact(Guid? EmploymentId, long People, Guid? UnitId, Guid? LocationId, IReadOnlyDictionary<string, decimal> Values);

/// <summary>A group of an executive drill-down after the privacy rules: its key, the people it covers, and its values, or none when the group is under the small-group floor.</summary>
public sealed record ExecutiveGroup(string? Key, long? People, IReadOnlyDictionary<string, decimal>? Values, bool Suppressed);

/// <summary>
/// The pure rules of the executive workspace (slice S1.69c; FR-HRM-WSP-27 to -29, -32, -33; R-1393, R-1394): the small-group floor, the roll-up of facts to a level and the
/// suppression that keeps a small group from being worked out from the others. No number here is statutory: the floor's suggestion of 5 is the slice's privacy default (finding 5).
/// </summary>
public static class ExecutiveRules
{
    /// <summary>The floor used while <c>hrm.exec.min_group_size</c> is not set (0): groups of fewer than five people show no figure (slice S1.69 finding 5, open point 2).</summary>
    public const int SuggestedFloor = 5;

    /// <summary>The smallest floor a customer can set: a group of one person is never shown as a group (R-1393).</summary>
    public const int LowestFloor = 2;

    /// <summary>The floor in force: the setting, or the suggestion while it is not set; never below <see cref="LowestFloor"/>.</summary>
    public static int Floor(int setting) => setting <= 0 ? SuggestedFloor : Math.Max(LowestFloor, setting);

    /// <summary>The strictest floor of several companies in view (each company may set its own; a figure across companies keeps the largest).</summary>
    public static int Floor(IEnumerable<int> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var floors = settings.Select(Floor).ToList();
        return floors.Count == 0 ? SuggestedFloor : floors.Max();
    }

    /// <summary>The people a set of facts covers: each named employment once, plus the counted weights of facts that name nobody.</summary>
    public static long People(IEnumerable<ExecutiveFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var named = new HashSet<Guid>();
        long counted = 0;
        foreach (var f in facts)
        {
            if (f.EmploymentId is { } id)
            {
                named.Add(id);
            }
            else
            {
                counted += f.People;
            }
        }

        return named.Count + counted;
    }

    /// <summary>The sum of each value over the facts.</summary>
    public static Dictionary<string, decimal> Sum(IEnumerable<ExecutiveFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var sums = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var f in facts)
        {
            foreach (var (key, value) in f.Values)
            {
                sums[key] = sums.GetValueOrDefault(key) + value;
            }
        }

        return sums;
    }

    /// <summary>
    /// The facts rolled up to an aggregated level: by unit (department), by location, or by the region of the location (<paramref name="regionOf"/>; a location without a region is the group
    /// with no key, as is a fact with no unit or location). The groups come out largest first, then by key.
    /// </summary>
    public static IReadOnlyList<(string? Key, long People, Dictionary<string, decimal> Values)> Roll(IEnumerable<ExecutiveFact> facts, string level, Func<Guid, string?> regionOf)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(regionOf);
        Func<ExecutiveFact, string?> key = level switch
        {
            ExecutiveLevels.Department => f => f.UnitId?.ToString(),
            ExecutiveLevels.Location => f => f.LocationId?.ToString(),
            ExecutiveLevels.Region => f => f.LocationId is { } l ? regionOf(l) : null,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not an aggregated level."),
        };
        return [.. facts.GroupBy(key)
            .Select(g => (g.Key, People(g), Sum(g)))
            .OrderByDescending(g => g.Item2).ThenBy(g => g.Key ?? "￿", StringComparer.Ordinal)];
    }

    /// <summary>
    /// The small-group floor over the groups of one level (R-1393): a group of fewer people than the floor shows no number. When exactly one group is hidden and the total is shown, the
    /// next smallest group is hidden too, so the hidden one cannot be worked out as the total less the others.
    /// </summary>
    public static IReadOnlyList<ExecutiveGroup> Suppress(IReadOnlyList<(string? Key, long People, Dictionary<string, decimal> Values)> groups, int floor)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var hidden = groups.Select(g => g.People < floor).ToArray();
        if (hidden.Count(h => h) == 1 && groups.Count > 1)
        {
            var next = Enumerable.Range(0, groups.Count).Where(i => !hidden[i]).OrderBy(i => groups[i].People).ThenBy(i => groups[i].Key ?? "￿", StringComparer.Ordinal).First();
            hidden[next] = true;
        }

        return [.. groups.Select((g, i) => hidden[i] ? new ExecutiveGroup(g.Key, null, null, true) : new ExecutiveGroup(g.Key, g.People, g.Values, false))];
    }

    /// <summary>Whether a whole figure is shown: the people it covers reach the floor, or nobody is covered and every value is zero (a zero points to nobody).</summary>
    public static bool Shown(long people, int floor, IReadOnlyDictionary<string, decimal>? values = null) =>
        people >= floor || (people == 0 && (values is null || values.Values.All(v => v == 0)));

    /// <summary>An exact percentage of two counts as decimal text with two places (half away from zero), or null when nothing was counted.</summary>
    public static string? Percent(decimal part, decimal whole) =>
        whole <= 0 ? null : Math.Round(100m * part / whole, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>An exact decimal as text, with no trailing zeros (money and units are shown from text, never from a float).</summary>
    public static string Exact(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>The months from the first day of <paramref name="from"/>'s month to <paramref name="to"/>'s month, each as (first day, last day), at most <paramref name="most"/> months.</summary>
    public static IReadOnlyList<(DateOnly First, DateOnly Last)> Months(DateOnly from, DateOnly to, int most)
    {
        var months = new List<(DateOnly, DateOnly)>();
        for (var m = new DateOnly(from.Year, from.Month, 1); m <= to && months.Count < most; m = m.AddMonths(1))
        {
            months.Add((m, m.AddMonths(1).AddDays(-1)));
        }

        return months;
    }
}
