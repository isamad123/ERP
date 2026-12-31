using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Reports;

/// <summary>
/// One standard attendance report as an exportable list (slice S1.30b, FR-HRM-ATT-19, FR-ADM-DAT-04): the export engine asks as the person who requested the
/// file, so the report's own permission and data scope apply row by row exactly as on screen. The filter of the export is the report's filter (the same names
/// as the URL); the cursor is the row offset. No report has a pay or salary column; the names are
/// personal and follow the field rules of the persons, as on screen (X3, R-3350). Departments and places stand
/// with their names and times in the company's own time (G35, R-3941; <see cref="ReportFiles"/>).
/// </summary>
internal sealed class AttendanceReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => AttendanceReportCodes.ExportType(reportCode);

    public string ReadPermission => AttendanceReportPermissions.Reports;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public IReadOnlyCollection<string> PersonNames => NamedRows.Columns;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<IAttendanceReportService>();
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
            ? JsonSerializer.Deserialize<AttendanceReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new AttendanceReportQuery()
            : new AttendanceReportQuery();
        var search = filter.Search is { Length: > 0 } ? filter : new AttendanceReportQuery
        {
            CompanyId = filter.CompanyId, From = filter.From, To = filter.To, UnitId = filter.UnitId, BranchId = filter.BranchId, LocationId = filter.LocationId,
            EmploymentId = filter.EmploymentId, Search = query.Search, Status = filter.Status, Kind = filter.Kind, MinAgeDays = filter.MinAgeDays,
        };
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<IAttendanceReportService>().ReadRowsAsync(reportCode, search, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is { } read)
        {
            await services.GetRequiredService<ReportFiles>().ShapeAsync(read.Rows, query.CompanyId ?? filter.CompanyId, cancellationToken).ConfigureAwait(false);
        }

        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Shown)
            : new ExportPage(new List<JsonObject>(), null, []);
    }
}
