using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Contracts.Publications;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>
/// The report of one publication as an exportable list (slice S1.24c, FR-HRM-DOC-06, FR-ADM-DAT-04): one row per person in the audience with the unit and whether and when they accepted. The export
/// engine asks as the requester, so the publication's read permission and data scope apply; the filter carries <c>publicationId</c>.
/// </summary>
internal sealed class PublicationExportReader(PublicationService service) : IExportRowReader
{
    public string Code => PublicationEvents.ExportType;

    public string ReadPermission => PublicationPermissions.Read;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>(
        [
            (new ExportColumn("employee_no", "employeeNo", null, false), "visible"),
            (new ExportColumn("name", "name", null, false), "visible"),
            (new ExportColumn("unit", "unit", null, false), "visible"),
            (new ExportColumn("status", "status", null, false), "visible"),
            (new ExportColumn("acknowledged_at", "acknowledgedAt", null, false), "visible"),
        ]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var empty = new ExportPage(new List<JsonObject>(), null, []);
        if (query.Filter.ValueKind != JsonValueKind.Object || !query.Filter.TryGetProperty("publicationId", out var p) || !Guid.TryParse(p.GetString(), out var id))
        {
            return empty;
        }

        var report = await service.ReportAsync(id, cancellationToken).ConfigureAwait(false);
        if (report.Body is not PublicationReport body)
        {
            return empty;
        }

        var people = body.NotYet.Concat(body.Done).ToList();
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var slice = people.Skip(offset).Take(limit).ToList();
        var rows = slice.Select(x => new JsonObject
        {
            ["employeeNo"] = x.EmployeeNo,
            ["name"] = x.Name,
            ["unit"] = x.Unit.TryGetValue("en", out var u) ? u : null,
            ["status"] = x.AcknowledgedAt is null ? "pending" : "accepted",
            ["acknowledgedAt"] = x.AcknowledgedAt?.ToString("O", CultureInfo.InvariantCulture),
        }).ToList();
        return new ExportPage(rows, offset + slice.Count < people.Count ? (offset + slice.Count).ToString(CultureInfo.InvariantCulture) : null, []);
    }
}
