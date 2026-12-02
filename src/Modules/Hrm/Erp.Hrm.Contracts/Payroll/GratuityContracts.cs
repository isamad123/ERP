namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// What is asked of the gratuity calculator (slice S1.37 Build item 7): the employment and the date. The service counted ends on the earlier of the date and the
/// leaving date (the employment's separation date, or the last working day of an accepted or completed separation). <see cref="PolicyVersionId"/> replaces the
/// <c>gratuity</c> policy the employee's assignments would give by one version of the employee's company (any status, a draft included): the impact preview of a
/// new version (Build item 10). Null: the version in force by the S1.23 assignments.
/// </summary>
public sealed record GratuityRequest(Guid EmploymentId, DateOnly AsOf, Guid? PolicyVersionId = null);

/// <summary>
/// The gratuity a person has earned on a date (slice S1.37 Build item 7; FR-HRM-PAY-26, FR-HRM-CMP-04, -07). <see cref="Status"/>:
/// <list type="bullet">
/// <item><c>calculated</c>: <see cref="Amount"/> is the figure (it may be zero when the counted service is zero);</item>
/// <item><c>not_entitled</c>: the policy says the person has earned nothing on the date (below its minimum service, its entitlement rule not met, or a leaving kind
/// it excludes); <see cref="Amount"/> is zero and <see cref="ReasonKey"/> names why;</item>
/// <item><c>rule_missing</c>: no <c>gratuity</c> policy applies to the person on the date (S1.43 shows "rule not configured" and refuses completion, FR-XM-29;
/// S1.44b accrues nothing and reports it); never zero;</item>
/// <item><c>incomplete</c>: a policy applies but cannot be worked out (unreadable parameters, no wage, a wage component without a fixed amount, a missing or wrong
/// table, a table in another currency, a formula that cannot be evaluated); <see cref="ReasonKey"/> names the problem; never zero.</item>
/// </list>
/// The figures behind the amount (service, counted years, wage) and every step of the calculation (<see cref="Steps"/>, plain text with every number, policy version,
/// table version and row) are given for the trace. Every amount is salary-class data (GHR-06): this contract applies no permission, data scope or field security; a
/// caller answering a person checks them itself (the endpoint does).
/// </summary>
public sealed record GratuityAmount(
    Guid EmploymentId,
    DateOnly AsOf,
    DateOnly? ServiceEnd,
    string Status,
    decimal? Amount,
    string? CurrencyCode,
    string? ReasonKey,
    string? PolicyCode,
    Guid? PolicyVersionId,
    DateOnly? ServiceStart,
    int? ServiceYears,
    int? ServiceMonths,
    int? ServiceDays,
    decimal? CountedYears,
    decimal? Wage,
    string? SeparationKind,
    IReadOnlyList<string> Steps)
{
    public const string Calculated = "calculated";
    public const string NotEntitled = "not_entitled";
    public const string RuleMissing = "rule_missing";
    public const string Incomplete = "incomplete";

    /// <summary>True when <see cref="Amount"/> is a figure a settlement or an accrual may use (calculated, or not entitled with zero).</summary>
    public bool IsFigure => Status is Calculated or NotEntitled;
}

/// <summary>
/// The gratuity calculator (slice S1.37 Build item 7, ruling Q5): one answer for the three slices that need it: final settlement (S1.43, through the
/// <c>gratuity</c> <see cref="ISettlementCalculator"/>), the monthly liability accrual (S1.44b job <c>hrm.liability_accrue</c>: the balance on a period's last day, the
/// movement being the difference from the previous balance) and the "as of today" figure HR sees (<c>GET /api/hrm/employments/{id}/gratuity</c>). Everything the law
/// decides is a parameter of the <c>gratuity</c> policy that applies to the person by the S1.23 assignments (pack default, customer override); no number of any law is
/// in the code (AS-4, R-002, R-239). In-process, both hosts; reads through the caller's HR context (a job chunk's transaction sees its own rows).
/// </summary>
public interface IGratuityCalculator
{
    /// <summary>The gratuity on the date; null when the employment does not exist.</summary>
    Task<GratuityAmount?> AmountAsync(GratuityRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// What a final settlement asks a settlement calculator (contract of slice S1.43 Build item 3, ruling Q7, CR-099; first implementation S1.37b): the employment, the last
/// working day (the date the line is worked out on) and the separation kind when the settlement knows it (null: read from the employment's accepted or completed
/// separation).
/// </summary>
public sealed record SettlementCalculationRequest(Guid EmploymentId, DateOnly LastWorkingDay, string? SeparationKind = null);

/// <summary>
/// One settlement line as a calculator worked it out (S1.43 Build item 3). <see cref="Kind"/> is the <c>hrm.final_settlement_lines.kind</c> the line takes (the
/// calculator's code). <see cref="Status"/>: <c>calculated</c> (the amount is the line; zero is a figure), <c>not_applicable</c> (the rules give nothing: zero with
/// <see cref="ReasonKey"/>), <c>rule_missing</c> (no rule: the line is "rule not configured" and the settlement cannot complete, ruling Q1, FR-XM-29), <c>incomplete</c>
/// (a rule exists but cannot be worked out: <see cref="ReasonKey"/>; completion refused likewise). Amounts are salary-class data: no access check is applied here.
/// </summary>
public sealed record SettlementLineOutcome(
    string Kind,
    string Status,
    decimal? Amount,
    string? CurrencyCode,
    string? ReasonKey,
    string? RuleCode,
    Guid? RuleVersionId,
    IReadOnlyList<string> Steps)
{
    public const string Calculated = "calculated";
    public const string NotApplicable = "not_applicable";
    public const string RuleMissing = "rule_missing";
    public const string Incomplete = "incomplete";

    /// <summary>True when a settlement may complete with this line (S1.43 refuses completion otherwise).</summary>
    public bool AllowsCompletion => Status is Calculated or NotApplicable;
}

/// <summary>
/// A calculator of one kind of final settlement line (slice S1.43 Build item 3, ruling Q7, CR-099; defined here by S1.37b, its first implementation, so S1.43 finds it
/// in place). A module registers one per line kind it owns (in both hosts); S1.43 asks every registered calculator and makes one line of each answer. The first is
/// the gratuity calculator (code <c>gratuity</c>, S1.37b); S1.43 adds notice and other rules the same way. No calculator answers zero for a missing rule.
/// </summary>
public interface ISettlementCalculator
{
    /// <summary>The line kind (one of <c>hrm.final_settlement_lines.kind</c>, for example <c>gratuity</c>).</summary>
    string Code { get; }

    /// <summary>The line of the employment's settlement; null when the employment does not exist.</summary>
    Task<SettlementLineOutcome?> CalculateAsync(SettlementCalculationRequest request, CancellationToken cancellationToken);
}

/// <summary>The permission of the gratuity figure (slice S1.37 Build item 9, CR-110 Q9): read the gratuity a person has earned on a date; amounts also need the salary class.</summary>
public static class GratuityPermissions
{
    public const string Read = "hrm.pay.gratuity.read";

    /// <summary>The hand-written permission codes of this part (declared in <c>permissions.json</c>).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read];
}
