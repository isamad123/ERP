using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Reports;

/// <summary>A sort of a cloned report: one of its own columns and a direction (<c>asc</c> or <c>desc</c>).</summary>
public sealed record ReportCloneSort(string? Column, string? Direction);

/// <summary>What a person keeps of a standard report as their own view (slice S1.69d item 20; FR-HRM-RPT-03): a name, the columns they chose, the filters the report offers, a sort and, for a report that groups, the grouping.</summary>
public sealed record ReportCloneRequest(string? Name, IReadOnlyList<string>? Columns, IReadOnlyDictionary<string, string>? Filters, ReportCloneSort? Sort, string? GroupBy);

/// <summary>
/// Clone a standard report into a saved view (slice S1.69d item 20; FR-HRM-RPT-03; R-1580): the report builder of this release is the saved view over a catalogued report, not a designer.
/// A view keeps only what the report itself offers: columns from the report's own row class, filters its catalogue entry names, a sort on a chosen column. It writes no query and gives no column the
/// caller could not read in the report itself (the report applies the data scope and field security each time it runs).
/// </summary>
public interface IReportCloneService
{
    Task<PeopleResult> CloneAsync(string code, ReportCloneRequest request, CancellationToken cancellationToken);
}
