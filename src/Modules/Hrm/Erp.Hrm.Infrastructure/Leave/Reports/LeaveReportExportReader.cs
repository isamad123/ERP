using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Leave.Reports;

/// <summary>
/// One standard leave report as an exportable list (slice S1.33b, FR-HRM-LVE-10, FR-ADM-DAT-04): the export engine asks as the person who requested the file, so the
/// report's own permission and data scope apply row by row exactly as on screen. The filter of the export is the report's filter (the same names as the URL); the
/// cursor is the row offset. No report has a pay or salary column; the names are
/// personal and follow the field rules of the persons, as on screen (X3, R-3350). Departments and places stand
/// with their names and times in the company's own time (G35, R-3941; <see cref="ReportFiles"/>).
/// </summary>
internal sealed class LeaveReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => LeaveReportCodes.ExportType(reportCode);

    public string ReadPermission => LeavePermissions.ReportsRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public IReadOnlyCollection<string> PersonNames => NamedRows.Columns;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<ILeaveReportService>();
        var columns = new List<(ExportColumn, string)>();
        foreach (var c in service.ColumnsOf(reportCode) ?? [])
        {
            columns.Add((new ExportColumn(c.Key, c.JsonName, NamedRows.ClassOf(c.Key), false), await service.ColumnAccessAsync(companyId, c.Key, cancellationToken).ConfigureAwait(false)));
        }

        return await services.GetRequiredService<ReportFiles>().HeadedAsync(columns, companyId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<LeaveReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new LeaveReportQuery()
            : new LeaveReportQuery();
        var search = filter.Search is { Length: > 0 } ? filter : new LeaveReportQuery
        {
            CompanyId = filter.CompanyId, UnitId = filter.UnitId, EmploymentId = filter.EmploymentId, LeaveTypeId = filter.LeaveTypeId, LeaveYear = filter.LeaveYear,
            From = filter.From, To = filter.To, Search = query.Search, Status = filter.Status,
        };
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<ILeaveReportService>().ReadRowsAsync(reportCode, search, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is { } read)
        {
            await services.GetRequiredService<ReportFiles>().ShapeAsync(read.Rows, query.CompanyId ?? filter.CompanyId, cancellationToken).ConfigureAwait(false);
        }

        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(CultureInfo.InvariantCulture), p.Shown)
            : new ExportPage(new List<JsonObject>(), null, []);
    }
}
