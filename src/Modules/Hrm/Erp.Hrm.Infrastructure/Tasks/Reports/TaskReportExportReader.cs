using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Tasks.Reports;

/// <summary>
/// One task report as an exportable list (slice S1.67b item 14, FR-HRM-TFA-58): the export engine asks as the person who requested the file, so the report's permission, the
/// individual-level permission and the data scope apply exactly as on screen. The filter is the report's filter (the names of the URL); the cursor is the row offset. No
/// column holds a position, a comment or a reason.
/// </summary>
internal sealed class TaskReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => "hrm.rpt_tfa_" + reportCode;

    public string ReadPermission => TaskPermissions.ReportsRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var columns = services.GetRequiredService<ITaskReportService>().ColumnsOf(reportCode) ?? [];
        return await services.GetRequiredService<ReportFiles>().HeadedAsync([.. columns.Select(c => (new ExportColumn(c.Key, c.JsonName, c.FieldClass, false), "visible"))], companyId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<TaskReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new TaskReportQuery(null, null, null, null, null, null, null, null, null, null, null, null)
            : new TaskReportQuery(null, null, null, null, null, null, null, null, null, null, null, null);
        var search = filter.Search is { Length: > 0 } ? filter : filter with { Search = query.Search };
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<ITaskReportService>().ReadRowsAsync(reportCode, search, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is { } read)
        {
            await services.GetRequiredService<ReportFiles>().ShapeAsync(read.Rows, query.CompanyId ?? filter.CompanyId, cancellationToken).ConfigureAwait(false);
        }

        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), [])
            : new ExportPage(new List<JsonObject>(), null, []);
    }
}
