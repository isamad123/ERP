using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.WhatIf;

/// <summary>
/// The differences of a simulation as an exportable list (slice S1.75a item 1, FR-HRM-PAY-36, FR-ADM-DAT-04; export type <c>hrm.rpt_pay_whatif</c>; filter
/// <c>{"runId": ..., "changes": [...], "employmentIds": [...]}</c>): the only place a simulation's result is ever kept. The export engine asks as the requester, so the permission,
/// the scope and the salary class of the screen apply exactly; each page works its people out again (a page of 200 by employee number), so a file of 10,000 people is never
/// held whole. A caller who may not simulate gets a refusal, never an empty file.
/// </summary>
internal sealed class WhatIfExportReader(IServiceProvider services) : IExportRowReader
{
    private const int People = 200;

    private static readonly (string Key, string? Class)[] Columns =
    [
        ("employeeNo", null), ("componentCode", null), ("before", "salary"), ("after", "salary"), ("difference", "salary"), ("hypothetical", null), ("removed", null), ("problem", null),
    ];

    public string Code => WhatIfNames.ExportType;

    public string ReadPermission => WhatIfPermissions.Simulate;

    /// <summary>Pay of people (R-2626).</summary>
    public bool HoldsPay => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Columns.Select(c => (new ExportColumn(c.Key, c.Key, c.Class, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Filter.ValueKind != JsonValueKind.Object)
        {
            throw new ExportReaderRefusalException(WhatIfRules.RunOrPeriodRequired);
        }

        WhatIfInput? input;
        try
        {
            // The export dialog sends a filter of plain values: the change set may arrive as its JSON text.
            var filter = query.Filter.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.String
                ? new JsonObject(query.Filter.EnumerateObject().Select(p => new KeyValuePair<string, JsonNode?>(p.Name, p.Name == "changes" ? JsonNode.Parse(changes.GetString()!) : JsonNode.Parse(p.Value.GetRawText()))))
                : (JsonNode?)JsonNode.Parse(query.Filter.GetRawText());
            input = filter.Deserialize<WhatIfInput>(PaySnapshotCodec.Options);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new ExportReaderRefusalException(WhatIfRules.NoChanges);
        }

        var page = input is null ? null : await services.GetRequiredService<IWhatIfService>().ExportPageAsync(input, after, Math.Min(People, Math.Max(1, limit)), cancellationToken).ConfigureAwait(false);
        if (page is null)
        {
            throw new ExportReaderRefusalException(WhatIfRules.Forbidden);
        }

        var shown = page.Rows.Any(r => r["before"] is not null) ? new[] { "before", "after", "difference" } : [];
        return new ExportPage(page.Rows, page.Next, shown);
    }
}
