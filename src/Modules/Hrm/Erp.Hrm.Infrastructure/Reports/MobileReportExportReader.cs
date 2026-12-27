using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>One mobile administrator report as an exportable list (slice S1.69d item 19, FR-ADM-DAT-04): asked as the person who requested the file, so the permission applies as on screen. The filter is the window; the cursor is the row offset. No column names a person.</summary>
internal sealed class MobileReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => MobileReportPermissions.ExportType(reportCode);

    public string ReadPermission => MobileReportPermissions.Read;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var columns = services.GetRequiredService<IMobileReportService>().ColumnsOf(reportCode) ?? [];
        return Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. columns.Select(c => (new ExportColumn(c, c, null, false), "visible"))]);
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<MobileReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new MobileReportQuery(null, null)
            : new MobileReportQuery(null, null);
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<IMobileReportService>().ReadRowsAsync(reportCode, filter, offset, limit, cancellationToken).ConfigureAwait(false);
        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(CultureInfo.InvariantCulture), [])
            : new ExportPage(new List<System.Text.Json.Nodes.JsonObject>(), null, []);
    }
}
