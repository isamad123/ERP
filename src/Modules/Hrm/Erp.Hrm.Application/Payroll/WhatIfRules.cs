using System.Globalization;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The kinds of change a what-if simulation takes (slice S1.75a item 1, FR-HRM-PAY-36).</summary>
public static class WhatIfKinds
{
    /// <summary>Every compensation amount (of the chosen components) from a date rises or falls by a percentage.</summary>
    public const string Raise = "raise";

    /// <summary>A proposed compensation (structure and lines) from a date, as the retroactive preview takes it.</summary>
    public const string Compensation = "compensation";

    /// <summary>A stored version of a pay component, in place of the versions the snapshot froze for the component from its first day.</summary>
    public const string ComponentVersion = "component_version";

    /// <summary>A stored tax rule, contribution scheme or statutory table version, in place of what the snapshot froze.</summary>
    public const string PolicyVersion = "policy_version";

    /// <summary>People leave the run, or more people like an existing one join it (hypothetical employees).</summary>
    public const string Headcount = "headcount";

    public static IReadOnlyList<string> All { get; } = [Raise, Compensation, ComponentVersion, PolicyVersion, Headcount];
}

/// <summary>
/// One change of a change set. Which fields matter depends on <see cref="Kind"/>: <c>raise</c> takes <see cref="From"/>, <see cref="Percent"/>, <see cref="ComponentIds"/>
/// (all components when empty) and <see cref="EmploymentIds"/> (everybody when empty); <c>compensation</c> takes <see cref="From"/>, <see cref="StructureId"/> (the structure in
/// force when empty), <see cref="Lines"/> and <see cref="EmploymentIds"/>; <c>component_version</c> and <c>policy_version</c> take <see cref="VersionId"/> (and
/// <see cref="EmploymentIds"/>); <c>headcount</c> takes <see cref="Remove"/> and, for hypothetical people, <see cref="TemplateEmploymentId"/> and <see cref="Count"/>.
/// </summary>
public sealed record WhatIfChange(
    string? Kind,
    DateOnly? From = null,
    decimal? Percent = null,
    IReadOnlyList<Guid>? ComponentIds = null,
    Guid? StructureId = null,
    IReadOnlyList<RetroProposalLine>? Lines = null,
    Guid? VersionId = null,
    IReadOnlyList<Guid>? EmploymentIds = null,
    IReadOnlyList<Guid>? Remove = null,
    Guid? TemplateEmploymentId = null,
    int? Count = null);

/// <summary>The sums of one side of a comparison (what the engine worked out for a person or a group).</summary>
public sealed record WhatIfTotals(decimal Gross, decimal Reimbursements, decimal Deductions, decimal Net, decimal EmployerCost)
{
    public static WhatIfTotals Zero { get; } = new(0m, 0m, 0m, 0m, 0m);

    public static WhatIfTotals Of(PayCalculation c) => new(c.Gross, c.Reimbursements, c.Deductions, c.Net, c.EmployerCost);

    public static WhatIfTotals operator +(WhatIfTotals a, WhatIfTotals b) =>
        new(a.Gross + b.Gross, a.Reimbursements + b.Reimbursements, a.Deductions + b.Deductions, a.Net + b.Net, a.EmployerCost + b.EmployerCost);
}

/// <summary>One component of the comparison: what the snapshot as it is pays, what it pays with the changes, and the difference (after less before).</summary>
public sealed record WhatIfLine(Guid ComponentId, string Code, string Kind, bool Statutory, decimal Before, decimal After)
{
    public decimal Difference => After - Before;
}

/// <summary>
/// One person of a simulation: the totals and the lines before and after, whether anything about them changed, whether they are a hypothetical addition or removed from
/// the run, the problems that made either side incomplete (a side that is incomplete has no totals) and the after-calculation's trace steps of the components whose
/// amount differs (the explanation).
/// </summary>
public sealed record WhatIfPerson(
    Guid EmploymentId,
    bool Hypothetical,
    bool Removed,
    bool Changed,
    bool BeforeComplete,
    bool AfterComplete,
    WhatIfTotals Before,
    WhatIfTotals After,
    IReadOnlyList<WhatIfLine> Lines,
    IReadOnlyList<PayProblem> Problems,
    IReadOnlyList<PayTraceStep> Steps)
{
    /// <summary>Whether both sides have figures to compare (a removed or hypothetical person compares against nothing, which counts).</summary>
    public bool Comparable => (BeforeComplete || Hypothetical) && (AfterComplete || Removed);

    public decimal NetDifference => After.Net - Before.Net;
}

/// <summary>One component's difference over everybody comparable.</summary>
public sealed record WhatIfComponentTotal(Guid ComponentId, string Code, string Kind, bool Statutory, decimal Before, decimal After)
{
    public decimal Difference => After - Before;
}

/// <summary>The whole simulation: counts, the totals before and after over everybody comparable, the components and the net difference's biggest movers.</summary>
public sealed record WhatIfSummary(
    int Employees, int Changed, int Incomplete, int Hypothetical, int Removed, WhatIfTotals Before, WhatIfTotals After, IReadOnlyList<WhatIfComponentTotal> Components)
{
    public decimal NetDifference => After.Net - Before.Net;
}

/// <summary>
/// The what-if simulation's rules (slice S1.75a item 1; FR-HRM-PAY-36; the same method as the S1.36b and S1.37b previews and the S1.39a retroactive what-if): a change set is a
/// list of pure transformations of a stored <see cref="PaySnapshot"/>; the snapshot is calculated by today's engine as it was frozen (<see cref="RetroRules.Current"/>) and
/// again with the transformations in place, and the difference is read per person and per component. Pure: no database, no clock, nothing stored. A simulation never feeds a
/// pay run (FR-XM-05: locked results are never touched, nothing is written).
/// </summary>
public static class WhatIfRules
{
    private const string P = "errors.hrm.pay.whatif.";

    public const string Forbidden = P + "forbidden";
    public const string RunOrPeriodRequired = P + "run_or_period_required";
    public const string RunNotCalculated = P + "run_not_calculated";
    public const string NoChanges = P + "no_changes";
    public const string TooManyChanges = P + "too_many_changes";
    public const string TooManyPeople = P + "too_many_people";
    public const string KindUnknown = P + "kind_unknown";
    public const string FromInvalid = P + "from_invalid";
    public const string PercentRequired = P + "percent_required";
    public const string PercentOutOfRange = P + "percent_out_of_range";
    public const string LinesRequired = P + "lines_required";
    public const string ComponentRequired = P + "component_required";
    public const string StructureUnknown = P + "structure_unknown";
    public const string VersionRequired = P + "version_required";
    public const string VersionUnknown = P + "version_unknown";
    public const string PolicyTypeUnsupported = P + "policy_type_unsupported";
    public const string HeadcountEmpty = P + "headcount_empty";
    public const string CountInvalid = P + "count_invalid";
    public const string TemplateUnknown = P + "template_unknown";
    public const string RemoveUnknown = P + "remove_unknown";
    public const string SalaryClass = P + "salary_class_required";

    /// <summary>Why a person's change had no effect on their snapshot (informational; the person is listed as not changed).</summary>
    public const string NothingToChange = P + "nothing_to_change";

    public const string ComponentNotInRun = P + "component_not_in_run";
    public const string Unchanged = P + "unchanged";

    /// <summary>The most changes in one change set.</summary>
    public const int MostChanges = 10;

    /// <summary>The most people one simulation works out (the run's size class: a 10,000-employee run fits twice).</summary>
    public const int MostPeople = 25_000;

    /// <summary>The most hypothetical people one headcount change adds.</summary>
    public const int MostAdded = 1_000;

    /// <summary>The most people the answer lists (the biggest movers first); the totals always cover everybody.</summary>
    public const int MostListed = 500;

    /// <summary>The most percent a raise may name in either direction (a typing guard, not a rule of pay).</summary>
    public const decimal MostPercent = 1000m;

    /// <summary>Every problem and error key of the simulation (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        Forbidden, RunOrPeriodRequired, RunNotCalculated, NoChanges, TooManyChanges, TooManyPeople, KindUnknown, FromInvalid, PercentRequired, PercentOutOfRange, LinesRequired,
        ComponentRequired, StructureUnknown, VersionRequired, VersionUnknown, PolicyTypeUnsupported, HeadcountEmpty, CountInvalid, TemplateUnknown, RemoveUnknown, SalaryClass,
        NothingToChange, ComponentNotInRun,
    ];

    /// <summary>The structural checks of a change set that need no data (the service adds the checks that read the database).</summary>
    public static IReadOnlyDictionary<string, string[]> Validate(IReadOnlyList<WhatIfChange>? changes)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (changes is not { Count: > 0 })
        {
            errors["changes"] = [NoChanges];
            return errors;
        }

        if (changes.Count > MostChanges)
        {
            errors["changes"] = [TooManyChanges];
            return errors;
        }

        for (var i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            var at = $"changes[{i.ToString(CultureInfo.InvariantCulture)}]";
            switch (c.Kind)
            {
                case WhatIfKinds.Raise:
                    if (c.Percent is not { } percent)
                    {
                        errors[at + ".percent"] = [PercentRequired];
                    }
                    else if (percent is < -100m or > MostPercent)
                    {
                        errors[at + ".percent"] = [PercentOutOfRange];
                    }

                    break;
                case WhatIfKinds.Compensation:
                    if (c.Lines is not { Count: > 0 })
                    {
                        errors[at + ".lines"] = [LinesRequired];
                    }
                    else if (c.Lines.Any(l => l.ComponentId is null))
                    {
                        errors[at + ".lines"] = [ComponentRequired];
                    }

                    break;
                case WhatIfKinds.ComponentVersion or WhatIfKinds.PolicyVersion:
                    if (c.VersionId is null)
                    {
                        errors[at + ".versionId"] = [VersionRequired];
                    }

                    break;
                case WhatIfKinds.Headcount:
                    if ((c.Remove?.Count ?? 0) == 0 && (c.Count ?? 0) == 0)
                    {
                        errors[at] = [HeadcountEmpty];
                    }
                    else if ((c.Count ?? 0) is < 0 or > MostAdded || (c.Count > 0 && c.TemplateEmploymentId is null))
                    {
                        errors[at + ".count"] = [CountInvalid];
                    }

                    break;
                default:
                    errors[at + ".kind"] = [KindUnknown];
                    break;
            }
        }

        return errors;
    }

    /// <summary>
    /// A percentage raise from <paramref name="from"/>: each compensation row (or the part of it) from that day on has its amounts (of <paramref name="components"/>, every
    /// one when null) multiplied by 1 + percent / 100, rounded to four places (as a revision typed by a person would be); percent and unit lines stay. A row that straddles the day
    /// is split in two with the same assignment. With no component named the earning components are raised (R-1331). Returns null when no amount changed.
    /// </summary>
    public static PaySnapshot? Raise(PaySnapshot s, DateOnly from, decimal percent, IReadOnlySet<Guid>? components)
    {
        ArgumentNullException.ThrowIfNull(s);
        var factor = 1m + (percent / 100m);
        // R-1331: with no component named, a raise is a raise of pay: the amounts of earning components; deductions, reimbursements and informational amounts stay unless named.
        components = components is { Count: > 0 } ? components : s.Components.Where(c => c.Kind == "earning").Select(c => c.ComponentId).ToHashSet();
        var changed = false;
        var rows = new List<SnapshotCompensation>();
        foreach (var c in s.Compensation.OrderBy(x => x.ValidFrom).ThenBy(x => x.AssignmentId))
        {
            if (c.ValidTo is { } end && end <= from)
            {
                rows.Add(c);
                continue;
            }

            var scaled = c with { Lines = [.. c.Lines.Select(l => Scale(l, factor, components, ref changed))] };
            if (c.ValidFrom >= from)
            {
                rows.Add(scaled);
            }
            else
            {
                rows.Add(c with { ValidTo = from });
                rows.Add(scaled with { ValidFrom = from });
            }
        }

        return changed ? s with { Compensation = rows } : null;
    }

    private static SnapshotCompensationLine Scale(SnapshotCompensationLine l, decimal factor, IReadOnlySet<Guid>? components, ref bool changed)
    {
        if (l.Amount is not { } amount || components is null || !components.Contains(l.ComponentId))
        {
            return l;
        }

        var raised = PayRounding.Internal(amount * factor);
        changed |= raised != amount;
        return l with { Amount = raised };
    }

    /// <summary>The compensation rows with a proposed arrangement from <paramref name="from"/> in place of what was in force from then on (the S1.39a preview's rule).</summary>
    public static IReadOnlyList<SnapshotCompensation> ProposedCompensation(
        IReadOnlyList<SnapshotCompensation> existing, DateOnly from, Guid structureId, string currency, IReadOnlyList<RetroProposalLine> lines)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(lines);
        var kept = existing.Where(c => c.ValidFrom < from).Select(c => c.ValidTo is null || c.ValidTo > from ? c with { ValidTo = from } : c).ToList();
        kept.Add(new SnapshotCompensation(Guid.Empty, structureId, from, null, currency,
            [.. lines.Select(l => new SnapshotCompensationLine(l.ComponentId!.Value, l.Amount, l.Percent, l.Units)).OrderBy(l => l.ComponentId)]));
        return kept;
    }

    /// <summary>
    /// The snapshot with <paramref name="version"/> as the component's version from its first day: versions of the component that start on or after that day are dropped, one in
    /// force across it ends there. Null when the snapshot does not hold the component (the run never paid it).
    /// </summary>
    public static PaySnapshot? ComponentVersion(PaySnapshot s, Guid componentId, SnapshotVersion version)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(version);
        if (s.Components.All(c => c.ComponentId != componentId))
        {
            return null;
        }

        var components = s.Components.Select(c =>
        {
            if (c.ComponentId != componentId)
            {
                return c;
            }

            var versions = c.Versions.Where(v => v.ValidFrom < version.ValidFrom)
                .Select(v => v.ValidTo is null || v.ValidTo > version.ValidFrom ? v with { ValidTo = version.ValidFrom } : v).ToList();
            versions.Add(version);
            return c with { Versions = versions };
        }).ToList();
        return s with { Components = components };
    }

    /// <summary>
    /// A hypothetical employee like the template's snapshot: the same facts, a deterministic identity of its own (the template's id and the number), and the inputs the template
    /// had named for the new identity. Nothing about a real person is touched.
    /// </summary>
    public static PaySnapshot Clone(PaySnapshot template, Guid employmentId)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template with
        {
            Employment = template.Employment with { EmploymentId = employmentId },
            Inputs = [.. template.Inputs.Select(i => i with { EmploymentId = employmentId })],
        };
    }

    /// <summary>The identity of the <paramref name="index"/>th hypothetical person like <paramref name="template"/>: the same every time, never an id a real employment can have.</summary>
    public static Guid HypotheticalId(Guid template, int index)
    {
        Span<byte> bytes = stackalloc byte[16];
        template.TryWriteBytes(bytes);
        var n = BitConverter.GetBytes(index);
        for (var i = 0; i < n.Length; i++)
        {
            bytes[12 + i] ^= n[i];
        }

        bytes[7] = (byte)((bytes[7] & 0x0F) | 0xF0); // the version nibble (the high byte of the third group in a Guid's own byte order) is one no UUID generator of ours produces (v7 and v4 are 7 and 4)
        return new Guid(bytes);
    }

    /// <summary>Compares one person's two calculations: the lines by component (statutory ones included: tax and contributions follow the change), the totals and the steps of what moved.</summary>
    public static WhatIfPerson Compare(Guid employmentId, PayCalculation? before, PayCalculation? after, bool hypothetical, bool removed)
    {
        var b = before is { Complete: true } ? before : null;
        var a = after is { Complete: true } ? after : null;
        var beforeLines = Group(b);
        var afterLines = Group(a);
        var lines = new List<WhatIfLine>();
        foreach (var id in beforeLines.Keys.Union(afterLines.Keys))
        {
            var x = beforeLines.GetValueOrDefault(id);
            var y = afterLines.GetValueOrDefault(id);
            var line = new WhatIfLine(id, y.Code ?? x.Code ?? id.ToString(), y.Kind ?? x.Kind ?? "earning", y.Statutory || x.Statutory, x.Amount, y.Amount);
            if (line.Before != 0m || line.After != 0m)
            {
                lines.Add(line);
            }
        }

        lines = [.. lines.OrderBy(l => l.Code, StringComparer.Ordinal)];
        var problems = new List<PayProblem>();
        if (before is { Complete: false })
        {
            problems.AddRange(before.Problems);
        }

        if (after is { Complete: false })
        {
            problems.AddRange(after.Problems);
        }

        var beforeTotals = b is null ? WhatIfTotals.Zero : WhatIfTotals.Of(b);
        var afterTotals = a is null ? WhatIfTotals.Zero : WhatIfTotals.Of(a);
        var moved = lines.Where(l => l.Difference != 0m).Select(l => l.Code).ToHashSet(StringComparer.Ordinal);
        var steps = a is null ? [] : a.Trace.Where(t => t.Component is { } c && moved.Contains(c)).ToList();
        var comparable = (b is not null || hypothetical) && (a is not null || removed);
        var changed = comparable && (hypothetical || removed || beforeTotals != afterTotals || lines.Any(l => l.Difference != 0m));
        return new WhatIfPerson(employmentId, hypothetical, removed, changed, b is not null, a is not null, beforeTotals, afterTotals, lines, problems.Distinct().ToList(), steps);
    }

    private static Dictionary<Guid, (decimal Amount, string? Code, string? Kind, bool Statutory)> Group(PayCalculation? c) =>
        c is null
            ? []
            : c.Lines.Where(l => l.Kind != "informational").GroupBy(l => l.ComponentId)
                .ToDictionary(g => g.Key, g => (g.Sum(l => l.Amount), (string?)g.First().Code, (string?)g.First().Kind, g.Any(l => l.Statutory)));

    /// <summary>
    /// Collects people one at a time (a run of 10,000 is read in batches and never held whole): the totals, the components, the counts and the biggest movers by the size of
    /// their net difference (then by the number, so the answer is the same every time).
    /// </summary>
    public sealed class Accumulator(int listed)
    {
        private readonly List<WhatIfPerson> movers = [];
        private readonly SortedDictionary<Guid, (string Code, string Kind, bool Statutory, decimal Before, decimal After)> components = [];
        private WhatIfTotals before = WhatIfTotals.Zero;
        private WhatIfTotals after = WhatIfTotals.Zero;
        private int employees;
        private int changed;
        private int incomplete;
        private int hypothetical;
        private int removed;
        private int candidates;

        /// <summary>How many people were worth listing (changed, or not comparable); the list holds at most the number asked for.</summary>
        public int Candidates => candidates;

        /// <summary>Adds one person; <paramref name="employeeNo"/> orders people whose movement is equal.</summary>
        public void Add(WhatIfPerson person, string employeeNo)
        {
            ArgumentNullException.ThrowIfNull(person);
            employees++;
            hypothetical += person.Hypothetical ? 1 : 0;
            removed += person.Removed ? 1 : 0;
            if (!person.Comparable)
            {
                incomplete++;
            }
            else
            {
                before += person.Before;
                after += person.After;
                foreach (var l in person.Lines)
                {
                    var t = components.GetValueOrDefault(l.ComponentId);
                    components[l.ComponentId] = (l.Code, l.Kind, t.Statutory || l.Statutory, t.Before + l.Before, t.After + l.After);
                }
            }

            if (person.Changed)
            {
                changed++;
            }

            if (person.Changed || !person.Comparable)
            {
                candidates++;
                order[person.EmploymentId] = employeeNo;
                movers.Add(person);
                if (movers.Count > listed * 2)
                {
                    Trim();
                }
            }
        }

        private readonly Dictionary<Guid, string> order = [];

        private void Trim()
        {
            var keep = Ranked().Take(listed).ToList();
            movers.Clear();
            movers.AddRange(keep);
        }

        private IEnumerable<WhatIfPerson> Ranked() =>
            movers.OrderBy(p => p.Comparable ? 1 : 0).ThenByDescending(p => Math.Abs(p.NetDifference))
                .ThenBy(p => order.GetValueOrDefault(p.EmploymentId), StringComparer.Ordinal).ThenBy(p => p.EmploymentId);

        /// <summary>The people worth listing, incomplete ones first (they need a person), then the biggest movers.</summary>
        public IReadOnlyList<WhatIfPerson> People() => [.. Ranked().Take(listed)];

        public WhatIfSummary Summary() =>
            new(employees, changed, incomplete, hypothetical, removed, before, after,
                [.. components.Select(kv => new WhatIfComponentTotal(kv.Key, kv.Value.Code, kv.Value.Kind, kv.Value.Statutory, kv.Value.Before, kv.Value.After))
                    .OrderBy(c => c.Code, StringComparer.Ordinal)]);
    }
}
