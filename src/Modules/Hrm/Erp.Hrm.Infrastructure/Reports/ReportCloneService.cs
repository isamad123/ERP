using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Kernel.Contracts.Views;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// Clone a standard HR report into a saved view of the caller's own (slice S1.69d item 20; FR-HRM-RPT-03; R-1580). The caller must be allowed to run the report; the columns are a subset of the
/// report's own columns (so a clone can never add a field the report does not show), the filters are the catalogue entry's, the sort is one of the chosen columns; the view is stored for the person
/// under the list key <c>hrm.report.&lt;code&gt;</c> through the kernel's saved views. Nothing is shared: sharing a view with a role keeps the kernel's own permission.
/// </summary>
internal sealed class ReportCloneService(ReportCatalogue catalogue, IHrReportService reports, IPermissionChecker permissions, ISavedViewService views) : IReportCloneService
{
    public const int MostFilters = 20;
    public const int MostValueLength = 100;
    public const string ListKeyPrefix = "hrm.report.";

    public async Task<PeopleResult> CloneAsync(string code, ReportCloneRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entry = catalogue.Entries.FirstOrDefault(e => e.Code == code && e.Kind == ReportCatalogue.ReportKind);
        if (entry is null || !code.StartsWith("hr.", StringComparison.Ordinal) || reports.ColumnsOf(code[3..]) is not { } own)
        {
            return PeopleResult.NotFound;
        }

        if (!await permissions.HasPermissionAsync(entry.Permission, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offered = own.Select(c => c.JsonName).ToList();
        var columns = request.Columns?.Select(c => c?.Trim() ?? string.Empty).ToList() ?? [];
        if (columns.Count == 0)
        {
            return Fail("columns", "errors.hrm.report.clone.columns_required");
        }

        if (columns.Count != columns.Distinct(StringComparer.Ordinal).Count() || columns.Any(c => !offered.Contains(c, StringComparer.Ordinal)))
        {
            return Fail("columns", "errors.hrm.report.clone.column_unknown");
        }

        var filters = new JsonObject();
        foreach (var (key, value) in request.Filters ?? new Dictionary<string, string>())
        {
            if (!entry.Filters.Contains(key, StringComparer.Ordinal) || key is "limit" or "offset" || filters.Count >= MostFilters)
            {
                return Fail("filters", "errors.hrm.report.clone.filter_unknown");
            }

            if (value is null || value.Length > MostValueLength || value.Any(char.IsControl))
            {
                return Fail("filters", "errors.hrm.report.clone.filter_value");
            }

            filters[key] = value;
        }

        if (!string.IsNullOrWhiteSpace(request.GroupBy))
        {
            if (!entry.Filters.Contains("groupBy", StringComparer.Ordinal))
            {
                return Fail("groupBy", "errors.hrm.report.clone.group_unsupported");
            }

            filters["groupBy"] = request.GroupBy.Trim();
        }

        JsonNode? sort = null;
        if (request.Sort is { Column: { Length: > 0 } sortColumn })
        {
            var direction = request.Sort.Direction?.Trim().ToLowerInvariant();
            if (!columns.Contains(sortColumn, StringComparer.Ordinal) || direction is not ("asc" or "desc"))
            {
                return Fail("sort", "errors.hrm.report.clone.sort_invalid");
            }

            sort = new JsonObject { ["field"] = sortColumn, ["direction"] = direction };
        }

        var definition = new JsonObject
        {
            ["filters"] = filters,
            ["sort"] = sort,
            ["columns"] = new JsonArray([.. columns.Select(c => (JsonNode)new JsonObject { ["field"] = c })]),
            ["clonedFrom"] = code,
        };
        var outcome = await views.CreateAsync(new SavedViewWrite(ListKeyPrefix + code[3..], request.Name, JsonSerializer.SerializeToElement(definition), null, null), cancellationToken).ConfigureAwait(false);
        if (outcome.View is { } view)
        {
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = view.Id, listKey = view.ListKey, name = view.Name, definition = view.Definition });
        }

        return outcome.Status switch
        {
            403 => PeopleResult.Forbidden(outcome.ErrorKey ?? "errors.access.forbidden"),
            409 => PeopleResult.Fields(new Dictionary<string, string[]> { [outcome.Field ?? "name"] = [outcome.ErrorKey ?? "errors.data.concurrency"] }),
            _ => PeopleResult.Fields(new Dictionary<string, string[]> { [outcome.Field ?? "name"] = [outcome.ErrorKey ?? "errors.views.invalid_definition"] }),
        };
    }

    private static PeopleResult Fail(string field, string key) => PeopleResult.Fields(new Dictionary<string, string[]> { [field] = [key] });
}
