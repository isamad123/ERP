using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Reports;

/// <summary>The window of a mobile administrator report: whole days; none given means the 30 days up to today.</summary>
public sealed record MobileReportQuery(DateOnly? From, DateOnly? To);

/// <summary>
/// The mobile administrator reports of HR (slice S1.69d item 19; FR-HRM-RPT-07): the permission <c>hrm.reports.mobile.read</c> opens them and the kernel's aggregates answer. Nothing here is scoped
/// to a person, because no row names one.
/// </summary>
public interface IMobileReportService
{
    /// <summary>The columns of a report, in answer order (the export's columns); null for an unknown code.</summary>
    IReadOnlyList<string>? ColumnsOf(string code);

    Task<PeopleResult> RunAsync(string code, MobileReportQuery query, int? limit, int? offset, CancellationToken cancellationToken);

    Task<(IReadOnlyList<JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, MobileReportQuery query, int offset, int limit, CancellationToken cancellationToken);
}
