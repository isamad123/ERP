namespace Erp.Kernel.Application.Access;

/// <summary>A shipped suggestion of a module's <c>Access/sod-rules.json</c> (inactive until the customer adds it, R-830); <see cref="ActiveRuleId"/> names the rule in force made from it.</summary>
public sealed record SodSuggestionView(
    string Code,
    string Module,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    string Severity,
    string Scope,
    string Left,
    string Right,
    Guid? ActiveRuleId);

/// <summary>One version of a customer's rule.</summary>
public sealed record SodRuleView(
    Guid Id,
    string Code,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string>? Description,
    string Severity,
    string Scope,
    string Left,
    string Right,
    string Source,
    string Module,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    string? Reason,
    bool Active,
    long RowVersion,
    DateTimeOffset UpdatedAt,
    string? UpdatedByName);

/// <summary>
/// A new rule: from a suggestion (<see cref="SuggestionCode"/>; severity may be changed) or written by the customer (code, name, scope and both sides).
/// </summary>
public sealed record SodRuleRequest(
    string? SuggestionCode,
    string? Code,
    IReadOnlyDictionary<string, string>? Name,
    IReadOnlyDictionary<string, string>? Description,
    string? Severity,
    string? Scope,
    string? Left,
    string? Right,
    string? Reason);

/// <summary>A change of a rule in force: its name, description or severity (its sides never change: end it and add another). The version read is required.</summary>
public sealed record SodRuleChangeRequest(IReadOnlyDictionary<string, string>? Name, IReadOnlyDictionary<string, string>? Description, string? Severity, string? Reason, long? RowVersion);

/// <summary>A finding: a refused or warned assignment or decision, or an acknowledged reported conflict.</summary>
public sealed record SodFindingView(
    Guid Id,
    DateTimeOffset At,
    Guid RuleId,
    string RuleCode,
    IReadOnlyDictionary<string, string> RuleName,
    Guid UserId,
    string? UserName,
    string Kind,
    string Outcome,
    string Left,
    string Right,
    Guid? CompanyId,
    string? Action,
    string? ObjectType,
    Guid? ObjectId,
    string? Note,
    Guid By,
    string? ByName);

/// <summary>One person who holds both sides of a user-scope rule in force today, the roles giving them, and whether an administrator acknowledged it.</summary>
public sealed record SodConflictLine(
    Guid UserId,
    string DisplayName,
    string Username,
    string UserStatus,
    Guid RuleId,
    string RuleCode,
    IReadOnlyDictionary<string, string> RuleName,
    string Severity,
    string Left,
    string LeftRole,
    string LeftVia,
    string Right,
    string RightRole,
    string RightVia,
    Guid? CompanyId,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedNote);

/// <summary>A role that alone holds both sides of a proposed user-scope rule (review S1.63c M1); <see cref="Baseline"/> when it is a shipped role.</summary>
public sealed record SodImpactRole(Guid Id, string Code, IReadOnlyDictionary<string, string> Name, bool Baseline);

/// <summary>What a proposed rule would meet today: the roles nobody could be given under a block rule and the number of people who hold both sides now.</summary>
public sealed record SodImpactView(IReadOnlyList<SodImpactRole> Roles, int People);

/// <summary>
/// Segregation-of-duties administration (slice S1.63c Build items 13, 14 and 16; FR-KRN-IAM-15, FR-ADM-ROL-08): the shipped suggestions, the customer's rules
/// (adding, changing and ending them is a change held for a second person while <c>iam.maker_checker.sensitive_roles</c> is on), the findings and the report
/// of who holds both sides today.
/// </summary>
public interface ISodService
{
    Task<IReadOnlyList<SodSuggestionView>> SuggestionsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SodRuleView>?> RulesAsync(bool history, CancellationToken cancellationToken);

    Task<AccessResult> AddRuleAsync(SodRuleRequest request, CancellationToken cancellationToken);

    Task<AccessResult> ChangeRuleAsync(Guid ruleId, SodRuleChangeRequest request, CancellationToken cancellationToken);

    Task<AccessResult> EndRuleAsync(Guid ruleId, string? reason, CancellationToken cancellationToken);

    /// <summary>The latest findings first, at most <paramref name="limit"/>, before <paramref name="before"/> (a finding id); null when the caller may not read them.</summary>
    Task<IReadOnlyList<SodFindingView>?> FindingsAsync(Guid? userId, Guid? before, int limit, CancellationToken cancellationToken);

    /// <summary>Everyone who holds both sides of a user-scope rule in force today; null when the caller may not read it.</summary>
    Task<IReadOnlyList<SodConflictLine>?> ConflictsAsync(CancellationToken cancellationToken);

    /// <summary>What a user-scope rule would meet today, before it is asked for (review S1.63c M1); null when the caller may not read rules.</summary>
    Task<SodImpactView?> ImpactAsync(string? scope, string? left, string? right, CancellationToken cancellationToken);

    /// <summary>Records that an administrator saw a reported conflict and keeps it for a stated reason (a finding of kind report, never a waiver of the rule).</summary>
    Task<AccessResult> AcknowledgeAsync(Guid ruleId, Guid userId, string? note, CancellationToken cancellationToken);
}
