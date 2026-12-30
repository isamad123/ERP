using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>
/// The exception report as an exportable list (FR-XM-32; G7, B77, R-3766): the entries of <c>GET /api/aud/exceptions</c>, with the same right for all companies. Codes and numbers, names of the people
/// who asked and decided, and the reasons they typed; no amount.
/// </summary>
public sealed class ExceptionExportReader(IExceptionReport report, ICallerAccess caller) : IExportRowReader
{
    public const string Source = "aud.exceptions";

    private static readonly ExportColumn[] Columns =
    [
        new("occurred_at", "occurredAt", null, false), new("event_type", "eventType", null, false), new("flag", "flag", null, false), new("about", "about", null, false),
        new("decided_by", "decidedByName", null, false), new("requested_by", "requestedByName", null, false), new("reason", "reason", null, false),
    ];

    public string Code => Source;

    public string ReadPermission => AuditPermissions.ViewSecurityEvents;

    /// <summary>No amount in it (R-2626).</summary>
    public bool HoldsPay => false;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Columns.Select(c => (c, "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await caller.CoversCompanyAsync(AuditPermissions.ViewSecurityEvents, null, cancellationToken).ConfigureAwait(false))
        {
            return new ExportPage([], null, []); // the events belong to no company: a role for one company reads none of them, as on the page
        }

        DateTimeOffset? Date(string name) => query.Filter.ValueKind == JsonValueKind.Object && query.Filter.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        var page = await report.ReadAsync(Date("from"), Date("to"), after, limit, cancellationToken).ConfigureAwait(false);
        return new ExportPage([.. page.Items.Select(i => new JsonObject
        {
            ["occurredAt"] = i.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["eventType"] = i.EventType,
            ["flag"] = i.Flag,
            ["about"] = string.Join(", ", i.About),
            ["decidedByName"] = i.DecidedByName,
            ["requestedByName"] = i.RequestedByName,
            ["reason"] = i.Reason,
        })], page.Next, []);
    }
}
