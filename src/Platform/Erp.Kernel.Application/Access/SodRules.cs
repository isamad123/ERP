using System.Text.RegularExpressions;
using Erp.Kernel.Contracts.Access;

namespace Erp.Kernel.Application.Access;

/// <summary>One segregation-of-duties rule version as the checks use it (iam.sod_rules; slice S1.63c, FR-KRN-IAM-15).</summary>
public sealed record SodRule(
    Guid Id,
    string Code,
    IReadOnlyDictionary<string, string> Name,
    string Severity,
    string Scope,
    string Left,
    string Right,
    DateOnly ValidFrom,
    DateOnly? ValidTo)
{
    public const string Block = "block";
    public const string Warn = "warn";
    public const string UserScope = "user";
    public const string DocumentScope = "document";

    public bool IsBlock => Severity == Block;

    /// <summary>In force on the date: the eff trait's '[)' range.</summary>
    public bool ActiveOn(DateOnly date) => ValidFrom <= date && (ValidTo is null || ValidTo > date);

    /// <summary>The other side of the rule when <paramref name="code"/> is one of its sides; null otherwise.</summary>
    public string? OtherSide(string code) =>
        string.Equals(Left, code, StringComparison.Ordinal) ? Right : string.Equals(Right, code, StringComparison.Ordinal) ? Left : null;
}

/// <summary>
/// One permission a person holds, or would hold, through one role assignment (own or through a group) for a company (null: all) and a period ('[)' dates;
/// null end: open). <see cref="IsNew"/> marks what the change being checked adds.
/// </summary>
public sealed record SodHolding(string Permission, Guid RoleId, string RoleCode, Guid? CompanyId, DateOnly From, DateOnly? To, bool IsNew, string Via = "user");

/// <summary>A rule a person breaks, with the two holdings that break it (scope user) or the action already done (scope document).</summary>
public sealed record SodConflict(SodRule Rule, SodHolding? Left, SodHolding? Right, Guid? CompanyId);

/// <summary>A rule named in an answer: its code, name and severity (the problem's <c>sod</c> extension and the warnings of a done change).</summary>
public sealed record SodHit(string Code, IReadOnlyDictionary<string, string> Name, string Severity, Guid UserId);

/// <summary>
/// The pure rules of segregation of duties (slice S1.63c Build item 13; R-830 to R-835). Nothing here reads the database: the service gives the rules
/// in force, the holdings and the actions, and these decide.
/// <list type="bullet">
/// <item>Scope <c>user</c>: a person breaks a rule when one holding gives the left permission and another (or the same) gives the right one, their periods
/// overlap and their companies overlap (an all-companies assignment overlaps every company). A change is checked only for conflicts it brings: at least
/// one side must be new, so a conflict that existed before (the report shows it) never stops an unrelated change.</item>
/// <item>Scope <c>document</c>: an action conflicts with the other side of each rule naming it; whether the person did that other side to the same record
/// is a database question the service asks.</item>
/// <item>Severity: one block rule refuses; warn rules only record and tell.</item>
/// </list>
/// </summary>
public static partial class SodRuleSet
{
    /// <summary>A code of a rule (letters, digits, dot and underscore; at most 40, the code kind of the data design).</summary>
    public static bool IsRuleCode(string? code) => code is not null && RuleCode().IsMatch(code);

    /// <summary>An action code of scope document: <c>verb:target</c> with the verbs of <see cref="SodActions"/> and a dotted target.</summary>
    public static bool IsActionCode(string? code) => code is not null && ActionCode().IsMatch(code);

    /// <summary>The verb and target of an action code; null when it is not one.</summary>
    public static (string Verb, string Target)? ParseAction(string? code)
    {
        if (!IsActionCode(code))
        {
            return null;
        }

        var colon = code!.IndexOf(':', StringComparison.Ordinal);
        return (code[..colon], code[(colon + 1)..]);
    }

    public static string Action(string verb, string target) => verb + ":" + target;

    /// <summary>
    /// The problem with a rule's definition, or null: severity and scope known, two different sides, of the scope's kind (a permission the customer's
    /// catalogue knows for scope user; an action code for scope document).
    /// </summary>
    public static string? CheckDefinition(string? severity, string? scope, string? left, string? right, Func<string, bool> knownPermission)
    {
        ArgumentNullException.ThrowIfNull(knownPermission);
        if (severity is not (SodRule.Block or SodRule.Warn))
        {
            return SodCodes.ErrorSeverity;
        }

        if (scope is not (SodRule.UserScope or SodRule.DocumentScope))
        {
            return SodCodes.ErrorScope;
        }

        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return SodCodes.ErrorSide;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return SodCodes.ErrorSameSides;
        }

        if (scope == SodRule.DocumentScope)
        {
            return IsActionCode(left) && IsActionCode(right) ? null : SodCodes.ErrorSide;
        }

        return knownPermission(left) && knownPermission(right) ? null : SodCodes.ErrorUnknownPermission;
    }

    /// <summary>True when the two '[)' periods share a day.</summary>
    public static bool Overlap(DateOnly fromA, DateOnly? toA, DateOnly fromB, DateOnly? toB) =>
        fromA < (toB ?? DateOnly.MaxValue) && fromB < (toA ?? DateOnly.MaxValue);

    /// <summary>True when the two company limits share a company (null: all companies).</summary>
    public static bool SameCompany(Guid? a, Guid? b) => a is null || b is null || a == b;

    /// <summary>The narrower of two overlapping company limits (null only when both are all companies).</summary>
    private static Guid? Narrower(Guid? a, Guid? b) => a ?? b;

    /// <summary>
    /// The user-scope rules in force on <paramref name="today"/> that the holdings break, one conflict per rule (the first pair found, new holdings first).
    /// With <paramref name="onlyNew"/> a pair counts only when at least one side is new (a change is checked for what it brings).
    /// </summary>
    public static IReadOnlyList<SodConflict> UserConflicts(IEnumerable<SodRule> rules, IReadOnlyList<SodHolding> holdings, DateOnly today, bool onlyNew)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(holdings);
        var found = new List<SodConflict>();
        var ordered = holdings.OrderByDescending(h => h.IsNew).ToList();
        foreach (var rule in rules.Where(r => r.Scope == SodRule.UserScope && r.ActiveOn(today)).OrderBy(r => r.Code, StringComparer.Ordinal))
        {
            var lefts = ordered.Where(h => h.Permission == rule.Left && Current(h, today)).ToList();
            var rights = ordered.Where(h => h.Permission == rule.Right && Current(h, today)).ToList();
            var pair = lefts.SelectMany(l => rights.Select(r => (l, r)))
                .FirstOrDefault(p => (!onlyNew || p.l.IsNew || p.r.IsNew) && Overlap(p.l.From, p.l.To, p.r.From, p.r.To) && SameCompany(p.l.CompanyId, p.r.CompanyId));
            if (pair.l is not null)
            {
                found.Add(new SodConflict(rule, pair.l, pair.r, Narrower(pair.l.CompanyId, pair.r.CompanyId)));
            }
        }

        return found;
    }

    /// <summary>A holding not ended before the day (today's and later assignments count; ended ones never do).</summary>
    private static bool Current(SodHolding holding, DateOnly today) => holding.To is null || holding.To > today;

    /// <summary>The document-scope rules in force on <paramref name="today"/> that name <paramref name="action"/>, with the other side to look for.</summary>
    public static IReadOnlyList<(SodRule Rule, string Other)> DocumentPartners(IEnumerable<SodRule> rules, string action, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return [.. rules.Where(r => r.Scope == SodRule.DocumentScope && r.ActiveOn(today))
            .Select(r => (Rule: r, Other: r.OtherSide(action)))
            .Where(x => x.Other is not null)
            .Select(x => (x.Rule, x.Other!))
            .OrderBy(x => x.Rule.Code, StringComparer.Ordinal)];
    }

    /// <summary>True when one of the conflicts is of a block rule: the change or decision is refused.</summary>
    public static bool Refuses(IEnumerable<SodConflict> conflicts) => conflicts.Any(c => c.Rule.IsBlock);

    public static SodHit Hit(SodConflict conflict, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return new SodHit(conflict.Rule.Code, conflict.Rule.Name, conflict.Rule.Severity, userId);
    }

    [GeneratedRegex("^[a-z][a-z0-9_.]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex RuleCode();

    [GeneratedRegex("^(create|change|request|approve):[a-z][a-z0-9_]*(\\.[a-z0-9_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex ActionCode();
}
