using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts.Compliance;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// One generic register as an exportable list (slice S1.46a Build item 2, "export through S1.16"; FR-HRM-CPL-02, FR-ADM-DAT-04): the export type is <c>hrm.cpl_register.&lt;kind&gt;</c>. The export engine asks as the
/// person who requested the file, so the register's data (attendance report scope, payroll results with the salary class) applies row by row exactly as on screen. The request names the columns of the
/// template (field and label) and the filter <c>{companyId, from, to, payRunId}</c>; the cursor is the row offset.
/// </summary>
internal sealed class RegisterExportReader(IServiceProvider services, string registerKind) : IExportRowReader
{
    public string Code => ComplianceEvents.RegisterExportType + "." + registerKind;

    public string ReadPermission => CompliancePermissions.RegistersRun;

    /// <summary>Only the wage register (R-2626).</summary>
    public bool HoldsPay => registerKind == ComplianceRules.WageRegister;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    /// <summary>The statutory wage register keeps its names (R-3350).</summary>
    public IReadOnlyCollection<string> PersonNames => registerKind == ComplianceRules.WageRegister ? [] : [RegisterService.NameColumn];

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var keys = await services.GetRequiredService<IRegisterService>().ColumnKeysAsync(registerKind, companyId, cancellationToken).ConfigureAwait(false);
        if (registerKind == ComplianceRules.WageRegister)
        {
            return [.. keys.Select(k => (new ExportColumn(k, k, k is not "employeeNo" and not RegisterService.NameColumn ? "salary" : null, false), "visible"))];
        }

        // The names of the muster roll are those of the attendance report behind it (X3, R-3350).
        var names = await services.GetRequiredService<Application.Attendance.IAttendanceReportService>().ColumnAccessAsync(companyId, Reports.NamedRows.FirstName, cancellationToken).ConfigureAwait(false);
        return [.. keys.Select<string, (ExportColumn, string)>(k => k == RegisterService.NameColumn ? (new ExportColumn(k, k, "personal", false), names) : (new ExportColumn(k, k, null, false), "visible"))];
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<Application.Compliance.RegisterQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new Application.Compliance.RegisterQuery(null, null, null, null, null)
            : new Application.Compliance.RegisterQuery(null, null, null, null, null);
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<IRegisterService>().ReadRowsAsync(registerKind, filter with { Search = query.Search }, offset, limit, cancellationToken).ConfigureAwait(false);
        return page is { } p
            ? new ExportPage([.. p.Rows], p.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Shown)
            : new ExportPage(new List<JsonObject>(), null, []);
    }
}
