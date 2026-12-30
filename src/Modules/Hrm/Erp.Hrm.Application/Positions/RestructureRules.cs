using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Positions;

/// <summary>The kinds of step of a restructure.</summary>
public static class RestructureKinds
{
    public const string Move = "move";
    public const string Merge = "merge";
    public const string Split = "split";
    public const string Reassign = "reassign";

    public static IReadOnlyList<string> All { get; } = [Move, Merge, Split, Reassign];
}

/// <summary>A step of a restructure, as read from its plan (positions are named by code: a position is its code, its rows are its versions).</summary>
public abstract record PlanStep;

/// <summary>Move a position to another organization unit and/or another reporting position; <see cref="MoveHolders"/> also moves the people in it to the unit.</summary>
public sealed record MoveStep(string Position, Guid? OrgUnitId, string? ReportsTo, bool ClearReportsTo, bool MoveHolders) : PlanStep;

/// <summary>Merge a position into another: its people go there, it is closed, and with <see cref="AddBudget"/> its budget is added to the other's.</summary>
public sealed record MergeStep(string From, string Into, bool AddBudget) : PlanStep;

/// <summary>One new position made by a split, with the people who go into it.</summary>
public sealed record SplitPart(string Code, string? Title, Guid? OrgUnitId, decimal BudgetedFte, IReadOnlyList<Guid> Holders);

/// <summary>Split a position into new ones: the named people move into the parts and the source keeps <see cref="RemainingFte"/> (0 closes it).</summary>
public sealed record SplitStep(string From, decimal RemainingFte, IReadOnlyList<SplitPart> Parts) : PlanStep;

/// <summary>Reassign people to a position (and, optionally, an organization unit).</summary>
public sealed record ReassignStep(string To, IReadOnlyList<Guid> EmploymentIds, Guid? OrgUnitId) : PlanStep;

/// <summary>A holder of a position on the effective date.</summary>
public sealed record HolderFact(Guid EmploymentId, decimal Fte);

/// <summary>A position as the impact view sees it on the effective date (the row in force, its budget and its people).</summary>
public sealed record PositionFact(string Code, string Title, Guid OrgUnitId, string? ReportsTo, decimal BudgetedFte, IReadOnlyList<HolderFact> Holders);

/// <summary>One line of the strength before and after.</summary>
public sealed record StrengthLine(string Code, string Title, decimal BudgetBefore, decimal FilledBefore, decimal BudgetAfter, decimal FilledAfter, bool Closed, bool IsNew);

/// <summary>What publishing would do: the strength before and after, reporting lines that would break, people whose position would end, positions over budget, and problems that stop it.</summary>
public sealed record RestructureImpact(
    IReadOnlyList<StrengthLine> Positions,
    IReadOnlyList<(string Position, string ReportsTo)> BrokenLines,
    IReadOnlyList<(string Position, IReadOnlyList<Guid> People)> EndedWithPeople,
    IReadOnlyList<string> OverBudget,
    IReadOnlyList<(int Step, string Error, string? Subject)> Problems)
{
    /// <summary>Publishing can go ahead when nothing stops it: no problem, nobody left in a closed position and nobody over a budget.</summary>
    public bool CanPublish => Problems.Count == 0 && EndedWithPeople.Count == 0 && OverBudget.Count == 0;
}

/// <summary>
/// Pure rules of the restructure tool (slice S1.73a instalment 2; FR-HRM-POS-05, R-959): how a step's plan is read and checked, and the impact of the steps worked out on the positions
/// in force on the effective date without writing anything. The impact is the same arithmetic the publish then does through the position and employment services.
/// </summary>
public static class RestructureRules
{
    public const int MaxSteps = 200;
    public const int CodeLength = 40;

    public const string StatusDraft = "draft";
    public const string StatusPending = "pending_approval";
    public const string StatusApproved = "approved";
    public const string StatusPublished = "published";
    public const string StatusRejected = "rejected";
    public const string StatusCancelled = "cancelled";

    public const string DocumentType = "hrm.restructure";

    public const string BadKind = "errors.hrm.restructure.bad_kind";
    public const string BadPlan = "errors.hrm.restructure.bad_plan";
    public const string TooManySteps = "errors.hrm.restructure.too_many_steps";
    public const string UnknownPosition = "errors.hrm.restructure.unknown_position";
    public const string PositionTwice = "errors.hrm.restructure.position_twice";
    public const string SameCode = "errors.hrm.restructure.same_position";
    public const string ChangedTwice = "errors.hrm.restructure.position_changed_twice";
    public const string CodeTaken = "errors.hrm.restructure.new_code_taken";
    public const string NotHeld = "errors.hrm.restructure.person_not_in_position";
    public const string PersonTwice = "errors.hrm.restructure.person_twice";
    public const string NegativeBudget = "errors.hrm.restructure.negative_budget";
    public const string NothingToDo = "errors.hrm.restructure.nothing_to_do";
    public const string NotDraft = "errors.hrm.restructure.not_draft";
    public const string NotApproved = "errors.hrm.restructure.not_approved";
    public const string DateInPast = "errors.hrm.restructure.date_in_past";
    public const string NoSteps = "errors.hrm.restructure.no_steps";
    public const string Blocked = "errors.hrm.restructure.blocked";
    public const string ChangedSinceApproval = "errors.hrm.restructure.changed_since_approval";
    public const string StepFailed = "errors.hrm.restructure.step_failed";

    /// <summary>
    /// The event kind the people of a restructure are moved with (the reason code is the restructure's own). A kind listed in <c>hrm.employment_events.approval_kinds</c> is
    /// allowed: the restructure's approval, which fixes the people it moves, counts as each person's (review S1.73a M1, ruling R-1350).
    /// </summary>
    public const string PeopleEventKind = "transfer";

    /// <summary>
    /// The people a publication would move that its approval did not fix, and those it fixed that it would no longer move (review S1.73a M4): both empty means the publication
    /// moves exactly the people the approver saw. An approval without a fixed list (made before the review) fixes nothing, so every person counts as added.
    /// </summary>
    public static (IReadOnlyList<Guid> Added, IReadOnlyList<Guid> Removed) Differences(IReadOnlyCollection<Guid>? approved, IReadOnlyCollection<Guid> now)
    {
        ArgumentNullException.ThrowIfNull(now);
        var fixedSet = approved ?? [];
        return ([.. now.Except(fixedSet).Order()], [.. fixedSet.Except(now).Order()]);
    }

    public static bool IsKind(string? kind) => kind is not null && RestructureKinds.All.Contains(kind, StringComparer.Ordinal);

    private static string Key(string code) => code.Trim().ToLowerInvariant();

    // ================================================================== reading a plan

    /// <summary>Reads and checks a step's plan (its shape and its own numbers); positions and people are checked against the data by <see cref="Impact"/>.</summary>
    public static (PlanStep? Step, string? Error) Parse(string? kind, JsonElement plan)
    {
        if (plan.ValueKind != JsonValueKind.Object)
        {
            return (null, BadPlan);
        }

        try
        {
            switch (kind)
            {
                case RestructureKinds.Move:
                {
                    var position = Code(plan, "position");
                    var unit = OptionalGuid(plan, "orgUnitId");
                    var reportsTo = OptionalCode(plan, "reportsToPosition");
                    var clear = Flag(plan, "clearReportsTo");
                    if (position is null || (reportsTo is not null && clear))
                    {
                        return (null, BadPlan);
                    }

                    if (reportsTo is not null && Key(reportsTo) == Key(position))
                    {
                        return (null, SameCode);
                    }

                    if (unit is null && reportsTo is null && !clear)
                    {
                        return (null, NothingToDo);
                    }

                    return (new MoveStep(position, unit, reportsTo, clear, Flag(plan, "moveHolders")), null);
                }

                case RestructureKinds.Merge:
                {
                    var from = Code(plan, "from");
                    var into = Code(plan, "into");
                    if (from is null || into is null)
                    {
                        return (null, BadPlan);
                    }

                    return Key(from) == Key(into) ? (null, SameCode) : (new MergeStep(from, into, Flag(plan, "addBudget")), null);
                }

                case RestructureKinds.Split:
                {
                    var from = Code(plan, "from");
                    if (from is null || !plan.TryGetProperty("parts", out var partsElement) || partsElement.ValueKind != JsonValueKind.Array || partsElement.GetArrayLength() == 0)
                    {
                        return (null, BadPlan);
                    }

                    var remaining = Decimal(plan, "remainingFte") ?? 0m;
                    if (remaining < 0m)
                    {
                        return (null, NegativeBudget);
                    }

                    var parts = new List<SplitPart>();
                    var codes = new HashSet<string>(StringComparer.Ordinal) { Key(from) };
                    foreach (var p in partsElement.EnumerateArray())
                    {
                        var code = p.ValueKind == JsonValueKind.Object ? Code(p, "code") : null;
                        var budget = p.ValueKind == JsonValueKind.Object ? Decimal(p, "budgetedFte") : null;
                        if (code is null || budget is null)
                        {
                            return (null, BadPlan);
                        }

                        if (budget < 0m)
                        {
                            return (null, NegativeBudget);
                        }

                        if (!codes.Add(Key(code)))
                        {
                            return (null, SameCode);
                        }

                        var title = p.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()) ? t.GetString()!.Trim() : null;
                        parts.Add(new SplitPart(code, title, OptionalGuid(p, "orgUnitId"), budget.Value, Guids(p, "holders")));
                    }

                    return (new SplitStep(from, remaining, parts), null);
                }

                case RestructureKinds.Reassign:
                {
                    var to = Code(plan, "to");
                    var people = Guids(plan, "employmentIds");
                    return to is null || people.Count == 0 ? (null, BadPlan) : (new ReassignStep(to, people, OptionalGuid(plan, "orgUnitId")), null);
                }

                default:
                    return (null, BadKind);
            }
        }
        catch (FormatException)
        {
            return (null, BadPlan);
        }
    }

    private static string? Code(JsonElement e, string name)
    {
        var text = OptionalCode(e, name);
        return text;
    }

    private static string? OptionalCode(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (v.ValueKind != JsonValueKind.String)
        {
            throw new FormatException(name);
        }

        var t = v.GetString()!.Trim();
        return t.Length is 0 or > CodeLength ? throw new FormatException(name) : t;
    }

    private static Guid? OptionalGuid(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g) && g != Guid.Empty ? g : throw new FormatException(name);
    }

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static decimal? Decimal(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d
            : v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) ? s
            : throw new FormatException(name);
    }

    private static List<Guid> Guids(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException(name);
        }

        return [.. v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out var g) && g != Guid.Empty ? g : throw new FormatException(name))];
    }

    // ================================================================== the impact

    /// <summary>
    /// The impact of the steps on the positions in force on the effective date. <paramref name="positions"/> are the positions the steps name (and the ones they report to), as they
    /// are on that day. Nothing is written. A step that cannot run (an unknown position, a person not in the position, a code already used) is a problem with its step number.
    /// </summary>
    public static RestructureImpact Impact(IReadOnlyList<PlanStep> steps, IReadOnlyCollection<PositionFact> positions, IReadOnlySet<string> usedCodes)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(usedCodes);
        var state = positions.ToDictionary(p => Key(p.Code), p => new Sim(p), StringComparer.Ordinal);
        var before = positions.ToDictionary(p => Key(p.Code), p => (p.Title, p.BudgetedFte, Filled: p.Holders.Sum(h => h.Fte)), StringComparer.Ordinal);
        var problems = new List<(int, string, string?)>();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var created = new HashSet<string>(StringComparer.Ordinal);
        var moved = new HashSet<Guid>();
        var reportsRepointed = new HashSet<string>(StringComparer.Ordinal);

        // A position starts a new version at most once on the effective date (the position service refuses a second one): a later step that would write it again stops the plan here, not at publication.
        var written = new HashSet<string>(StringComparer.Ordinal);

        void Problem(int n, string error, string? subject = null) => problems.Add((n, error, subject));

        void Write(int n, string code)
        {
            if (!written.Add(Key(code)))
            {
                Problem(n, ChangedTwice, code);
            }
        }

        Sim? Find(int n, string code)
        {
            if (state.TryGetValue(Key(code), out var s))
            {
                return s;
            }

            Problem(n, UnknownPosition, code);
            return null;
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var n = i + 1;
            switch (steps[i])
            {
                case MoveStep move:
                {
                    if (Find(n, move.Position) is not { } p)
                    {
                        break;
                    }

                    touched.Add(Key(p.Code));
                    if (p.Closed)
                    {
                        Problem(n, PositionTwice, move.Position);
                        break;
                    }

                    Write(n, p.Code);
                    if (move.OrgUnitId is { } unit)
                    {
                        p.OrgUnitId = unit;
                    }

                    if (move.ReportsTo is { } to)
                    {
                        if (Find(n, to) is null)
                        {
                            break;
                        }

                        p.ReportsTo = to;
                        reportsRepointed.Add(Key(p.Code));
                    }

                    if (move.ClearReportsTo)
                    {
                        p.ReportsTo = null;
                        reportsRepointed.Add(Key(p.Code));
                    }

                    break;
                }

                case MergeStep merge:
                {
                    var from = Find(n, merge.From);
                    var into = Find(n, merge.Into);
                    if (from is null || into is null)
                    {
                        break;
                    }

                    if (from.Closed || into.Closed)
                    {
                        Problem(n, PositionTwice, from.Closed ? merge.From : merge.Into);
                        break;
                    }

                    touched.Add(Key(from.Code));
                    touched.Add(Key(into.Code));
                    Write(n, from.Code);
                    if (merge.AddBudget)
                    {
                        Write(n, into.Code);
                        into.Budget += from.Budget;
                    }

                    foreach (var h in from.Holders.ToList())
                    {
                        into.Holders.Add(h);
                    }

                    from.Holders.Clear();
                    from.Closed = true;
                    break;
                }

                case SplitStep split:
                {
                    if (Find(n, split.From) is not { } from)
                    {
                        break;
                    }

                    if (from.Closed)
                    {
                        Problem(n, PositionTwice, split.From);
                        break;
                    }

                    touched.Add(Key(from.Code));
                    var inSource = from.Holders.Select(h => h.EmploymentId).ToHashSet();
                    foreach (var part in split.Parts)
                    {
                        if (usedCodes.Contains(Key(part.Code)) || state.ContainsKey(Key(part.Code)))
                        {
                            Problem(n, CodeTaken, part.Code);
                            continue;
                        }

                        var sim = new Sim(new PositionFact(part.Code, part.Title ?? from.Title, part.OrgUnitId ?? from.OrgUnitId, from.ReportsTo, part.BudgetedFte, []));
                        foreach (var person in part.Holders)
                        {
                            if (!inSource.Contains(person))
                            {
                                Problem(n, NotHeld, person.ToString("D"));
                                continue;
                            }

                            if (!moved.Add(person))
                            {
                                Problem(n, PersonTwice, person.ToString("D"));
                                continue;
                            }

                            var holder = from.Holders.First(h => h.EmploymentId == person);
                            from.Holders.Remove(holder);
                            sim.Holders.Add(holder);
                        }

                        state[Key(part.Code)] = sim;
                        created.Add(Key(part.Code));
                        Write(n, part.Code);
                    }

                    if (split.RemainingFte == 0m || split.RemainingFte != from.Budget)
                    {
                        Write(n, from.Code);
                    }

                    from.Budget = split.RemainingFte;
                    from.Closed = split.RemainingFte == 0m;
                    break;
                }

                case ReassignStep reassign:
                {
                    if (Find(n, reassign.To) is not { } to)
                    {
                        break;
                    }

                    if (to.Closed)
                    {
                        Problem(n, PositionTwice, reassign.To);
                        break;
                    }

                    touched.Add(Key(to.Code));
                    foreach (var person in reassign.EmploymentIds.Distinct())
                    {
                        if (!moved.Add(person))
                        {
                            Problem(n, PersonTwice, person.ToString("D"));
                            continue;
                        }

                        var holder = state.Values.SelectMany(s => s.Holders).FirstOrDefault(h => h.EmploymentId == person);
                        var fte = holder?.Fte ?? 1m;
                        foreach (var s in state.Values)
                        {
                            s.Holders.RemoveAll(h => h.EmploymentId == person);
                        }

                        to.Holders.Add(new HolderFact(person, fte));
                    }

                    break;
                }
            }
        }

        var lines = new List<StrengthLine>();
        foreach (var (key, s) in state.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!touched.Contains(key) && !created.Contains(key) && !s.Changed)
            {
                continue;
            }

            var b = before.GetValueOrDefault(key);
            lines.Add(new StrengthLine(s.Code, s.Title, b.BudgetedFte, b.Filled, s.Budget, s.Holders.Sum(h => h.Fte), s.Closed, created.Contains(key)));
        }

        var closed = state.Where(x => x.Value.Closed).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var broken = state.Values.Where(s => !s.Closed && s.ReportsTo is not null && closed.Contains(Key(s.ReportsTo)) && !reportsRepointed.Contains(Key(s.Code)))
            .Select(s => (s.Code, s.ReportsTo!)).OrderBy(x => x.Code, StringComparer.Ordinal).ToList();
        var ended = state.Values.Where(s => s.Closed && s.Holders.Count > 0).Select(s => (s.Code, (IReadOnlyList<Guid>)s.Holders.Select(h => h.EmploymentId).ToList())).ToList();
        var over = state.Values.Where(s => !s.Closed && s.Budget > 0m && s.Holders.Sum(h => h.Fte) > s.Budget && (touched.Contains(Key(s.Code)) || created.Contains(Key(s.Code)))).Select(s => s.Code).ToList();
        return new RestructureImpact(lines, broken, ended, over, problems);
    }

    private sealed class Sim(PositionFact fact)
    {
        public string Code { get; } = fact.Code;

        public string Title { get; } = fact.Title;

        public Guid OrgUnitId { get; set; } = fact.OrgUnitId;

        public string? ReportsTo { get; set; } = fact.ReportsTo;

        public decimal Budget { get; set; } = fact.BudgetedFte;

        public bool Closed { get; set; }

        public List<HolderFact> Holders { get; } = [.. fact.Holders];

        public bool Changed => Closed || Budget != fact.BudgetedFte || OrgUnitId != fact.OrgUnitId || ReportsTo != fact.ReportsTo || Holders.Count != fact.Holders.Count;
    }
}
