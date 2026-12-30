using System.Globalization;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The classes of a parallel-run difference (slice S1.62a, finding 5; FR-HRM-PAY-35).</summary>
public static class ParallelClasses
{
    public const string Match = "match";
    public const string WithinTolerance = "within_tolerance";
    public const string AmountDifference = "amount_difference";
    public const string Rounding = "rounding";
    public const string OnlyLegacy = "only_legacy";
    public const string OnlyOurs = "only_ours";
    public const string Unmapped = "unmapped";
    public const string UnmatchedEmployee = "unmatched_employee";

    public static IReadOnlyList<string> All { get; } = [Match, WithinTolerance, AmountDifference, Rounding, OnlyLegacy, OnlyOurs, Unmapped, UnmatchedEmployee];

    /// <summary>Classes that need somebody's attention (a rounding-only difference and a difference within the tolerance do not).</summary>
    public static bool NeedsAttention(string cls) => cls is AmountDifference or OnlyLegacy or OnlyOurs or Unmapped or UnmatchedEmployee;
}

/// <summary>The tolerance of a comparison and the rounding unit (R-654). No default of any: the user chooses before the comparison is worked out.</summary>
public sealed record ParallelTolerance(decimal Amount, decimal Percent, decimal? RoundingUnit);

/// <summary>What the module knows about one employee in the period, from which cause hints are drawn (R-653). Never an amount of pay.</summary>
public sealed record ParallelFacts(
    bool JoinedInPeriod,
    bool LeftInPeriod,
    decimal UnpaidLeaveDays,
    IReadOnlySet<Guid> ArrearsComponents,
    IReadOnlySet<Guid> LoanComponents,
    int AttendanceExceptions,
    bool InRun,
    bool InLegacy)
{
    public static ParallelFacts None { get; } = new(false, false, 0m, new HashSet<Guid>(), new HashSet<Guid>(), 0, true, true);
}

/// <summary>One cause hint: a code and the evidence it rests on (a suggestion, never a conclusion).</summary>
public sealed record ParallelHint(string Code, IReadOnlyDictionary<string, string> Evidence);

/// <summary>
/// A legacy line after the mapping was applied: the key as the file has it, the employment it matched (or none), where its code maps (a component, net pay, or nothing).
/// </summary>
public sealed record ParallelLegacyLine(int RowNo, string Key, Guid? EmploymentId, string Code, Guid? ComponentId, bool IsNet, bool Mapped, decimal Amount);

/// <summary>What our run paid one employee: component amounts (a component with several lines is summed) and the net.</summary>
public sealed record ParallelOurResult(Guid EmploymentId, string EmployeeNo, IReadOnlyDictionary<Guid, decimal> Components, decimal? Net);

/// <summary>One difference row before it is stored.</summary>
public sealed record ParallelDifference(
    Guid? EmploymentId, string? EmployeeKey, Guid? ComponentId, string? ComponentCode, bool IsNet, decimal? LegacyAmount, decimal? OurAmount, decimal? Difference, string Class, IReadOnlyList<ParallelHint> Hints);

/// <summary>
/// The totals of a comparison (the report's head). <paramref name="Accepted"/> (G23, R-3637) are the employees whose differences outside the tolerance somebody accepted with a reason: a figure of
/// their own, never part of the matching share. <paramref name="AcceptedNetDifference"/> is what those acceptances come to in net pay (none: unknown, never zero).
/// </summary>
public sealed record ParallelSummary(
    int Employees, int Matching, int WithinTolerance, int Accepted, int Differing, decimal? MatchingFraction, decimal? TotalNetDifference, int AcceptedRows, decimal? AcceptedNetDifference, int Unexplained,
    IReadOnlyDictionary<string, int> ByClass);

/// <summary>
/// The comparison rules of the parallel-run tool (slice S1.62a Build item 3; FR-HRM-PAY-35). Pure: no database, no clock, no statutory value. Everything is exact decimal; a
/// difference is our amount less the legacy amount; the tolerance is the one the user chose (no default) and the rounding unit the customer's setting (no default).
/// An unmapped legacy component or an unmatched employee is a class of its own, never counted as zero.
/// </summary>
public static class ParallelRules
{
    public const decimal Quantum = 0.0001m;

    /// <summary>Money as stored: four places, away from zero is never needed because both sides are already exact to four places.</summary>
    public static decimal Round(decimal value) => decimal.Round(value, 4, MidpointRounding.ToEven);

    /// <summary>
    /// Classifies one pair of amounts. A missing side is <c>only_legacy</c> or <c>only_ours</c> (a present zero is not missing); equal is <c>match</c>;
    /// a difference at or below the rounding unit is <c>rounding</c>; otherwise at or below the absolute tolerance or the percent of the legacy amount is
    /// <c>within_tolerance</c>; anything else is <c>amount_difference</c>.
    /// </summary>
    public static string Classify(decimal? legacy, decimal? ours, ParallelTolerance tolerance)
    {
        ArgumentNullException.ThrowIfNull(tolerance);
        if (legacy is null && ours is null)
        {
            throw new ArgumentException("A comparison needs an amount on at least one side.");
        }

        if (legacy is null)
        {
            return ParallelClasses.OnlyOurs;
        }

        if (ours is null)
        {
            return ParallelClasses.OnlyLegacy;
        }

        var diff = Math.Abs(Round(ours.Value - legacy.Value));
        if (diff == 0m)
        {
            return ParallelClasses.Match;
        }

        if (tolerance.RoundingUnit is { } unit && unit > 0m && diff <= unit)
        {
            return ParallelClasses.Rounding;
        }

        if (diff <= tolerance.Amount || diff <= Round(Math.Abs(legacy.Value) * tolerance.Percent))
        {
            return ParallelClasses.WithinTolerance;
        }

        return ParallelClasses.AmountDifference;
    }

    /// <summary>The tolerance is complete when both numbers are given and not negative (no default: the user chooses).</summary>
    public static string? CheckTolerance(decimal? amount, decimal? percent)
    {
        if (amount is null || percent is null)
        {
            return "errors.hrm.parallel.tolerance_required";
        }

        return amount < 0m || percent < 0m || percent > 1m ? "errors.hrm.parallel.tolerance_invalid" : null;
    }

    /// <summary>
    /// Compares the legacy lines with our results. <paramref name="facts"/> gives the cause hints per employment (an employment without facts gets none).
    /// Order of the answer: unmatched employees, unmapped codes, then per employment (by employee number) the components in the order of their ids and net last.
    /// </summary>
    public static IReadOnlyList<ParallelDifference> Compare(
        IReadOnlyList<ParallelLegacyLine> legacy,
        IReadOnlyList<ParallelOurResult> ours,
        IReadOnlyDictionary<Guid, string> componentCodes,
        IReadOnlyDictionary<Guid, ParallelFacts> facts,
        ParallelTolerance tolerance)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(componentCodes);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(tolerance);
        var rows = new List<ParallelDifference>();

        // 1. Rows whose employee was not found: never dropped, one row per key and code.
        foreach (var g in legacy.Where(l => l.EmploymentId is null).GroupBy(l => (l.Key, l.Code)).OrderBy(g => g.Key.Key, StringComparer.Ordinal).ThenBy(g => g.Key.Code, StringComparer.Ordinal))
        {
            var sum = Round(g.Sum(l => l.Amount));
            rows.Add(new ParallelDifference(null, g.Key.Key, null, g.Key.Code, false, sum, null, null, ParallelClasses.UnmatchedEmployee, []));
        }

        // 2. Rows of a matched employee whose code has no mapping: reported as unmapped, never as zero.
        foreach (var g in legacy.Where(l => l.EmploymentId is not null && !l.Mapped).GroupBy(l => (Employment: l.EmploymentId!.Value, l.Key, l.Code)).OrderBy(g => g.Key.Key, StringComparer.Ordinal).ThenBy(g => g.Key.Code, StringComparer.Ordinal))
        {
            var sum = Round(g.Sum(l => l.Amount));
            var hints = new List<ParallelHint> { new("no_mapping", new Dictionary<string, string> { ["legacyCode"] = g.Key.Code }) };
            rows.Add(new ParallelDifference(g.Key.Employment, g.Key.Key, null, g.Key.Code, false, sum, null, null, ParallelClasses.Unmapped, hints));
        }

        // 3. Matched and mapped: per employment, component (or net).
        var mappedLegacy = legacy.Where(l => l.EmploymentId is not null && l.Mapped).ToList();
        var legacyBy = mappedLegacy.GroupBy(l => l.EmploymentId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var oursBy = ours.ToDictionary(o => o.EmploymentId);
        var employmentIds = legacyBy.Keys.Union(oursBy.Keys).ToList();
        var numberOf = employmentIds.ToDictionary(id => id, id => oursBy.TryGetValue(id, out var o) ? o.EmployeeNo : (legacyBy[id].Select(l => l.Key).FirstOrDefault() ?? string.Empty));
        foreach (var employment in employmentIds.OrderBy(id => numberOf[id], StringComparer.Ordinal).ThenBy(id => id))
        {
            legacyBy.TryGetValue(employment, out var theirs);
            oursBy.TryGetValue(employment, out var mine);
            var f = facts.TryGetValue(employment, out var known) ? known : ParallelFacts.None;
            f = f with { InRun = mine is not null, InLegacy = theirs is not null };
            var key = theirs?.Select(l => l.Key).FirstOrDefault() ?? mine?.EmployeeNo;

            var theirComponents = (theirs ?? []).Where(l => !l.IsNet).GroupBy(l => l.ComponentId!.Value).ToDictionary(g => g.Key, g => Round(g.Sum(l => l.Amount)));
            var ids = theirComponents.Keys.Union(mine?.Components.Keys ?? Enumerable.Empty<Guid>()).OrderBy(id => componentCodes.GetValueOrDefault(id) ?? string.Empty, StringComparer.Ordinal).ThenBy(id => id);
            foreach (var id in ids)
            {
                decimal? l = theirComponents.TryGetValue(id, out var lv) ? lv : null;
                decimal? o = mine is not null && mine.Components.TryGetValue(id, out var ov) ? Round(ov) : null;
                var cls = Classify(l, o, tolerance);
                rows.Add(new ParallelDifference(employment, key, id, componentCodes.GetValueOrDefault(id), false, l, o, l is not null && o is not null ? Round(o.Value - l.Value) : null, cls, Hints(cls, f, id)));
            }

            var theirNet = (theirs ?? []).Where(l => l.IsNet).ToList();
            if (theirNet.Count > 0 || mine?.Net is not null)
            {
                decimal? l = theirNet.Count > 0 ? Round(theirNet.Sum(x => x.Amount)) : null;
                decimal? o = mine?.Net is { } net ? Round(net) : null;
                if (l is not null || o is not null)
                {
                    var cls = Classify(l, o, tolerance);
                    rows.Add(new ParallelDifference(employment, key, null, "net", true, l, o, l is not null && o is not null ? Round(o.Value - l.Value) : null, cls, Hints(cls, f, null)));
                }
            }
        }

        return rows;
    }

    /// <summary>The cause hints of one difference: suggestions with their evidence (R-653). A matching or rounding-only row gets none.</summary>
    public static IReadOnlyList<ParallelHint> Hints(string cls, ParallelFacts facts, Guid? componentId)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (cls is ParallelClasses.Match or ParallelClasses.Rounding or ParallelClasses.WithinTolerance)
        {
            return [];
        }

        var hints = new List<ParallelHint>();
        if (cls == ParallelClasses.OnlyOurs && !facts.InLegacy)
        {
            hints.Add(new ParallelHint("employee_not_in_legacy", new Dictionary<string, string>()));
        }
        else if (cls == ParallelClasses.OnlyLegacy && !facts.InRun)
        {
            hints.Add(new ParallelHint("employee_not_in_run", new Dictionary<string, string>()));
        }
        else if (cls is ParallelClasses.OnlyLegacy or ParallelClasses.OnlyOurs)
        {
            hints.Add(new ParallelHint("component_one_side", new Dictionary<string, string> { ["side"] = cls == ParallelClasses.OnlyLegacy ? "legacy" : "ours" }));
        }

        if (facts.JoinedInPeriod)
        {
            hints.Add(new ParallelHint("joined_in_period", new Dictionary<string, string>()));
        }

        if (facts.LeftInPeriod)
        {
            hints.Add(new ParallelHint("left_in_period", new Dictionary<string, string>()));
        }

        if (facts.UnpaidLeaveDays > 0m)
        {
            hints.Add(new ParallelHint("unpaid_leave", new Dictionary<string, string> { ["days"] = facts.UnpaidLeaveDays.ToString("0.######", CultureInfo.InvariantCulture) }));
        }

        if (facts.AttendanceExceptions > 0)
        {
            hints.Add(new ParallelHint("attendance_exceptions", new Dictionary<string, string> { ["count"] = facts.AttendanceExceptions.ToString(CultureInfo.InvariantCulture) }));
        }

        if (componentId is { } c)
        {
            if (facts.ArrearsComponents.Contains(c))
            {
                hints.Add(new ParallelHint("arrears_line", new Dictionary<string, string>()));
            }

            if (facts.LoanComponents.Contains(c))
            {
                hints.Add(new ParallelHint("loan_installment", new Dictionary<string, string>()));
            }
        }

        return hints;
    }

    /// <summary>
    /// The report's head. An employee is <em>differing</em> when any of their rows needs attention and is not accepted, <em>accepted</em> when some need it and every one of them was accepted,
    /// <em>within tolerance</em> when every row is a match, within tolerance or rounding and at least one is not an exact match, otherwise <em>matching</em>. The matching share is matching and within
    /// tolerance: an accepted difference is still one (G23, R-3637). The total net difference is taken from net rows
    /// where both sides exist (none: unknown, never zero); an unmatched employee row is its own employee.
    /// </summary>
    public static ParallelSummary Summarize(IReadOnlyList<(Guid? EmploymentId, string? Key, string Class, bool Accepted, bool IsNet, decimal? Difference)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var byClass = ParallelClasses.All.ToDictionary(c => c, c => rows.Count(r => r.Class == c), StringComparer.Ordinal);
        var people = rows.GroupBy(r => r.EmploymentId?.ToString() ?? "key:" + r.Key).ToList();
        int match = 0, within = 0, accepted = 0, differing = 0;
        foreach (var p in people)
        {
            if (p.Any(r => ParallelClasses.NeedsAttention(r.Class) && !r.Accepted))
            {
                differing++;
            }
            else if (p.Any(r => ParallelClasses.NeedsAttention(r.Class)))
            {
                accepted++;
            }
            else if (p.Any(r => r.Class != ParallelClasses.Match))
            {
                within++;
            }
            else
            {
                match++;
            }
        }

        var net = rows.Where(r => r.IsNet && r.Difference is not null).ToList();
        decimal? netDifference = net.Count == 0 ? null : Round(net.Sum(r => r.Difference!.Value));
        decimal? fraction = people.Count == 0 ? null : Math.Round((decimal)(match + within) / people.Count, 4, MidpointRounding.ToEven);
        var acceptedRows = rows.Where(r => ParallelClasses.NeedsAttention(r.Class) && r.Accepted).ToList();
        var acceptedNet = acceptedRows.Where(r => r.IsNet && r.Difference is not null).ToList();
        decimal? acceptedNetDifference = acceptedNet.Count == 0 ? null : Round(acceptedNet.Sum(r => r.Difference!.Value));
        var unexplained = rows.Count(r => ParallelClasses.NeedsAttention(r.Class) && !r.Accepted);
        return new ParallelSummary(people.Count, match, within, accepted, differing, fraction, netDifference, acceptedRows.Count, acceptedNetDifference, unexplained, byClass);
    }

    /// <summary>A comparison is signed off only when every difference outside the tolerance is explained, that is accepted with a reason (G23, R-3638); asked at the request and at the approval.</summary>
    public static bool MaySignOff(ParallelSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.Unexplained == 0;
    }

    /// <summary>
    /// Whether a comparison may be signed off by <paramref name="signer"/>: not by somebody who imported, compared or accepted a difference of it (FR-XM-32). Returns the key of the refusal or null.
    /// </summary>
    public static string? CheckSigner(Guid signer, IEnumerable<Guid?> involved)
    {
        ArgumentNullException.ThrowIfNull(involved);
        return involved.Any(i => i == signer) ? "errors.hrm.parallel.own_comparison" : null;
    }

    /// <summary>
    /// The readiness item <c>parallel_run_reviewed</c> (Build item 5): not configured while the required number of cycles is unset (or not positive), passed when at least that
    /// many different pay runs have a current signed-off comparison, otherwise failed.
    /// </summary>
    public static ParallelReadiness Readiness(int? requiredCycles, int signedOffRuns) =>
        requiredCycles is not { } n || n <= 0 ? ParallelReadiness.NotConfigured : signedOffRuns >= n ? ParallelReadiness.Passed : ParallelReadiness.Failed;
}

/// <summary>The outcome of the parallel-run readiness item.</summary>
public enum ParallelReadiness
{
    NotConfigured,
    Failed,
    Passed,
}
