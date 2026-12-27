using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// The differences of a comparison as an exportable list (slice S1.62a Build item 5, FR-HRM-PAY-35, FR-ADM-DAT-04; export type <c>hrm.rpt_parallel_differences</c>; filter
/// <c>{"parallelRunId": ...}</c>): the export engine asks as the requester, so the permission, data scope and salary class of the screen apply exactly; the engine adds the watermark.
/// </summary>
internal sealed class ParallelExportReader(IServiceProvider services) : IExportRowReader
{
    public string Code => ParallelNames.DifferencesExportType;

    public string ReadPermission => ParallelPermissions.Read;

    /// <summary>Pay of people (R-2626).</summary>
    public bool HoldsPay => true;

    private static readonly (string Key, string? Class)[] Columns =
    [
        ("employeeNo", null), ("employeeKey", null), ("componentCode", null), ("isNet", null), ("class", null), ("legacyAmount", "salary"), ("ourAmount", "salary"), ("difference", "salary"), ("accepted", null), ("acceptedReason", null),
    ];

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Columns.Select(c => (new ExportColumn(c.Key, c.Key, c.Class, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Filter.ValueKind != JsonValueKind.Object || !query.Filter.TryGetProperty("parallelRunId", out var id) || !id.TryGetGuid(out var run))
        {
            return new ExportPage(new List<JsonObject>(), null, []);
        }

        var all = await services.GetRequiredService<IParallelRunService>().ExportRowsAsync(run, cancellationToken).ConfigureAwait(false);
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        if (all is null)
        {
            return new ExportPage(new List<JsonObject>(), null, []);
        }

        var page = all.Skip(offset).Take(limit).Select(r => (JsonObject)r.DeepClone()).ToList();
        return new ExportPage(page, offset + page.Count < all.Count ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null, page.Any(r => r["difference"] is not null) ? ["legacy_amount", "our_amount", "difference"] : []);
    }
}
