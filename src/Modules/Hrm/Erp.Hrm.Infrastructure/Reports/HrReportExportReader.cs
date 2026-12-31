using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// One standard HR report as an exportable list (slice S1.51a, FR-HRM-RPT-02, FR-ADM-DAT-04): the export engine asks as the person who requested the file, so the report's own permission, data scope and
/// personal-field rule apply row by row exactly as on screen. The filter of the export is the report's filter (the same names as the URL); the cursor is the row offset. No report has a pay or salary
/// column; the date of birth is marked personal and hidden from a caller who may not read it. Large exports run as export jobs of the S1.16 engine, a page at a time.
/// </summary>
internal sealed class HrReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => HrReportCodes.ExportType(reportCode);

    public string ReadPermission => HrReportPermissions.Read;

    /// <summary>No pay in it (R-2626), unless the customer classes a column so: the column then says it itself.</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public IReadOnlyCollection<string> PersonNames => NamedRows.Columns;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<IHrReportService>();
        var columns = new List<(ExportColumn Column, string Access)>();
        foreach (var c in service.ColumnsOf(reportCode) ?? [])
        {
            // Personal columns (the date of birth and, R-533, the names) follow the field rules of hrm.persons in the company.
            // A column of the job follows the rules of hrm.employment_assignments once the customer classed it (R-3197).
            var level = await service.JobColumnAsync(companyId, c.Key, cancellationToken).ConfigureAwait(false)
                ?? (c.FieldClass == "personal" ? await service.PersonFieldAsync(companyId, c.Key, cancellationToken).ConfigureAwait(false) : FieldAccessLevel.Editable);
            var access = level switch
            {
                FieldAccessLevel.Hidden => "hidden",
                FieldAccessLevel.Masked => "masked",
                _ => "visible",
            };
            columns.Add((new ExportColumn(c.Key, c.JsonName, c.FieldClass, false), access));
        }

        return columns;
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<HrReportQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new HrReportQuery()
            : new HrReportQuery();
        var search = filter.Search is { Length: > 0 } ? filter : new HrReportQuery
        {
            CompanyId = filter.CompanyId, AsOf = filter.AsOf, From = filter.From, To = filter.To, Days = filter.Days, UnitId = filter.UnitId, BranchId = filter.BranchId, LocationId = filter.LocationId,
            GradeId = filter.GradeId, EmploymentId = filter.EmploymentId, Search = query.Search, Status = filter.Status, Kind = filter.Kind, GroupBy = filter.GroupBy, Gender = filter.Gender, AgeFrom = filter.AgeFrom, AgeTo = filter.AgeTo,
        };
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<IHrReportService>().ReadRowsAsync(reportCode, search, offset, limit, cancellationToken).ConfigureAwait(false);
        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Shown)
            : new ExportPage(new List<JsonObject>(), null, []);
    }
}
