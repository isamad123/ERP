using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>
/// The export of the helpdesk report (FR-HRM-WSP-17, R-1560): the figures of <c>GET /api/hrm/helpdesk/report</c> as rows of measure, key and value. It asks the report service itself,
/// so the permission and the company scope are the report's own; it holds counts and rates only, never a ticket, a subject or a person.
/// </summary>
internal sealed class HelpdeskExportReader(IServiceProvider services) : IExportRowReader
{
    public const string ExportType = "hrm.rpt_erl_helpdesk";

    private static readonly string[] Columns = ["measure", "key", "value"];

    public string Code => ExportType;

    public string ReadPermission => HelpdeskPermissions.Reports;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Columns.Select(c => (new ExportColumn(c, c, null, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == JsonValueKind.Object ? query.Filter.Deserialize<Filter>(JsonSerializerOptions.Web) ?? new Filter() : new Filter();
        var result = await services.GetRequiredService<IHelpdeskService>().ReportAsync(filter.CompanyId, filter.From, filter.To, cancellationToken).ConfigureAwait(false);
        if (result.Outcome != PeopleOutcome.Done || result.Body is null)
        {
            throw new ExportReaderRefusalException("errors.hrm.report.helpdesk_not_permitted");
        }

        var rows = Flatten(JsonSerializer.SerializeToNode(result.Body, JsonSerializerOptions.Web)!.AsObject());
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = rows.Skip(offset).Take(limit).ToList();
        return new ExportPage(page, offset + page.Count < rows.Count ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null, []);
    }

    private static List<JsonObject> Flatten(JsonObject report)
    {
        var rows = new List<JsonObject>();
        foreach (var (measure, node) in report)
        {
            if (node is JsonObject group)
            {
                rows.AddRange(group.Select(entry => Row(measure, entry.Key, entry.Value)));
            }
            else
            {
                rows.Add(Row(measure, string.Empty, node));
            }
        }

        return rows;
    }

    private static JsonObject Row(string measure, string key, JsonNode? value) => new() { ["measure"] = measure, ["key"] = key, ["value"] = value?.DeepClone() };

    private sealed record Filter(Guid? CompanyId = null, DateOnly? From = null, DateOnly? To = null);
}
