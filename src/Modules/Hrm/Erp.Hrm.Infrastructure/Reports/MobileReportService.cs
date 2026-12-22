using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Erp.Kernel.Contracts.Sync;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// The mobile administrator reports (slice S1.69d item 19; FR-HRM-RPT-07; R-1572): the permission is HR's, the figures are the kernel's aggregates (<see cref="IMobileAdminReports"/>). A window
/// out of order or longer than 92 days is a 400 with the field key; the rows never carry a person's name, address, installation identifier or token.
/// </summary>
internal sealed class MobileReportService(IMobileAdminReports kernel, IPermissionChecker permissions) : IMobileReportService
{
    public const int MostRows = 500;
    public const int DefaultRows = 100;

    public IReadOnlyList<string>? ColumnsOf(string code) => kernel.ColumnsOf(code);

    public async Task<PeopleResult> RunAsync(string code, MobileReportQuery query, int? limit, int? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(MobileReportPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (kernel.ColumnsOf(code) is not { } columns)
        {
            return PeopleResult.NotFound;
        }

        var window = WindowOf(query);
        if (kernel.Check(window) is { } refused)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [query.To is null ? "from" : "to"] = [refused] });
        }

        var take = Math.Clamp(limit ?? DefaultRows, 1, MostRows);
        var skip = Math.Max(0, offset ?? 0);
        var page = await kernel.ReadAsync(code, window, skip, take, cancellationToken).ConfigureAwait(false);
        return page is null
            ? PeopleResult.NotFound
            : new PeopleResult(PeopleOutcome.Done, Body: new { code, columns, from = window.From, to = window.To, items = page.Rows, more = page.Next is not null, next = page.Next, total = page.Total, summary = page.Summary });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, MobileReportQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(MobileReportPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var window = WindowOf(query);
        if (kernel.Check(window) is not null)
        {
            return null;
        }

        var page = await kernel.ReadAsync(code, window, offset, limit, cancellationToken).ConfigureAwait(false);
        return page is null ? null : (page.Rows, page.Next);
    }

    private MobileReportWindow WindowOf(MobileReportQuery q)
    {
        var d = kernel.DefaultWindow();
        return new MobileReportWindow(q.From ?? (q.To is { } to ? to.AddDays(-29) : d.From), q.To ?? d.To);
    }
}
