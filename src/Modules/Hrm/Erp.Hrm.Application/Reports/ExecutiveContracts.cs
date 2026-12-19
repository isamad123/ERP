using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Reports;

/// <summary>
/// The filter of the executive dashboard and its drill-downs (slice S1.69c): a company (all companies in scope when empty), a period for the indicators that cover one (default: the
/// three months up to today), and for a drill-down the level and the department, location or region it stays inside. <see cref="Codes"/> limits the dashboard to the named indicators
/// (the screen asks for each tile on its own, in parallel, so the page waits only for its slowest figure; R-1398); none named means every indicator.
/// </summary>
public sealed record ExecutiveQuery(Guid? CompanyId, DateOnly? From, DateOnly? To, string? Level, Guid? UnitId, Guid? LocationId, string? Region, IReadOnlyList<string>? Codes = null);

/// <summary>The executive map's question (slice S1.69c item 15): the company, the day, and why the viewer looks (needed while the company asks for a purpose).</summary>
public sealed record ExecutiveMapQuery(Guid? CompanyId, DateOnly? Date, string? Purpose);

/// <summary>
/// The executive workspace (slice S1.69c items 12 to 17; FR-HRM-WSP-27 to -33, RPT-08, RPT-10): indicators defined as data in <c>Access/executive-indicators.json</c>, each evaluated by
/// the existing scoped query of the list behind it under the viewer's executive scope, aggregated by default, with a small-group floor, drill-downs to departments, locations and regions
/// and, only where authorised, a link to the individuals; the definitions page from the same entries; the compensation tile only with the salary class; and the executive map behind its
/// three switches.
/// </summary>
public interface IExecutiveDashboard
{
    /// <summary>Every indicator the caller may see, with its value, definition, as-of time and allowed levels; the answer says when it was made and which tiles may be kept offline.</summary>
    Task<PeopleResult> DashboardAsync(ExecutiveQuery query, CancellationToken cancellationToken);

    /// <summary>One indicator, with its groups at the asked level (or the link to the individuals). A level, unit, location or region outside the caller's scope is not found.</summary>
    Task<PeopleResult> IndicatorAsync(string code, ExecutiveQuery query, CancellationToken cancellationToken);

    /// <summary>The definitions of the indicators the caller may see, from the very entries the figures are evaluated from (FR-HRM-WSP-31).</summary>
    Task<PeopleResult> DefinitionsAsync(CancellationToken cancellationToken);

    /// <summary>The executive map (FR-HRM-WSP-30, MD-17): the S1.64c summary per site behind the tenant switch, the map permission and the executive workspace; every view is logged.</summary>
    Task<PeopleResult> MapAsync(ExecutiveMapQuery query, CancellationToken cancellationToken);
}
