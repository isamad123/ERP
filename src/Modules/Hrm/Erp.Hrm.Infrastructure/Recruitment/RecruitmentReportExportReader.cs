using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// One recruitment report as an exportable list (slice S1.66d item 21, FR-ADM-DAT-04): the export engine asks as the person who requested the file, so the report's permission and the data
/// scope of the requisition apply row by row exactly as on screen. The filter of the export is the report's filter; the cursor is the row offset. No column names or locates a person.
/// </summary>
internal sealed class RecruitmentReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => RecruitmentReportCodes.ExportType(reportCode);

    public string ReadPermission => RecruitmentPermissions.RecruitmentReportsRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var columns = services.GetRequiredService<IRecruitmentReportService>().ColumnsOf(reportCode) ?? [];
        return await services.GetRequiredService<ReportFiles>().HeadedAsync([.. columns.Select(c => (new ExportColumn(c, c, null, false), "visible"))], companyId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<RecruitmentReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new RecruitmentReportQuery(null, null, null, null, null)
            : new RecruitmentReportQuery(null, null, null, null, null);
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<IRecruitmentReportService>().ReadRowsAsync(reportCode, filter, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is { } read)
        {
            await services.GetRequiredService<ReportFiles>().ShapeAsync(read.Rows, query.CompanyId ?? filter.CompanyId, cancellationToken).ConfigureAwait(false);
        }

        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(CultureInfo.InvariantCulture), [])
            : new ExportPage(new List<System.Text.Json.Nodes.JsonObject>(), null, []);
    }
}
