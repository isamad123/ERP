using System.Text.Json;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>
/// The one question every outgoing file answers (slices S1.74d1 and S1.74d4; FR-KRN-INT-06, FR-ADM-INT-05): may this list, with these columns and this filter, leave without a person? Asked when an exchange is saved,
/// at every run, before the delivery, and when a kept copy is opened, so a rule that is new stops what was set up before it.
/// </summary>
public sealed class OutgoingLists(IEnumerable<IExportRowReader> readers, IExportService exports)
{
    /// <summary>
    /// Why not, or null. The list or a column is kept inside the product (R-2573); the company filter would be dropped in silence or names another company (R-2570); the export needs a second person or, for a sensitive
    /// field class, a reason (R-2074); or the export centre refuses it.
    /// </summary>
    public async Task<(int Status, string Key)?> ProblemAsync(ExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var check = await exports.CheckAsync(request, ct).ConfigureAwait(false); // first the person's own rights: nobody learns more than the export centre tells them
            var reader = readers.First(r => string.Equals(r.Code, request.Source?.Trim(), StringComparison.Ordinal));
            if (OutgoingListRules.ListKeptIn(reader.Code, reader.IsTable) is not null)
            {
                return (400, FileExchangeException.KeptIn);
            }

            var keys = (await reader.ColumnsAsync(request.CompanyId, ct).ConfigureAwait(false)).ToDictionary(c => c.Column.JsonName, c => c.Column.Key, StringComparer.Ordinal);
            if ((request.Columns ?? []).Any(c => c.Field?.Trim() is { } field && (reader.NeverReturned.Contains(field) || OutgoingListRules.ColumnKeptIn(reader.Code, keys.GetValueOrDefault(field, field)))))
            {
                return (400, FileExchangeException.KeptIn);
            }

            var companies = CompanyFilters(request.Query ?? default);
            if (companies.Count > 0 && (!reader.LimitsToCompany || companies.Any(c => c.ValueKind != JsonValueKind.String || !c.TryGetGuid(out var id) || id != request.CompanyId)))
            {
                return (400, FileExchangeException.CompanyFilter);
            }

            return check.NeedsApproval ? (400, FileExchangeException.NeedsApproval) : check.ReasonRequired ? (400, FileExchangeException.NeedsReason) : null;
        }
        catch (ExportException e)
        {
            return (e.Status is >= 400 and < 500 ? e.Status : 400, e.ErrorKey);
        }
    }

    /// <summary>What an exchange sends: its list without the names of people (R-3902).</summary>
    public ExportRequest Sent(ExportRequest request) => UnattendedFiles.WithoutNames(readers, request);

    /// <summary>The same for the columns of an exchange that is saved.</summary>
    public IReadOnlyList<string>? Sent(string source, IReadOnlyList<string>? columns) => UnattendedFiles.WithoutNames(readers, source, columns);

    /// <summary>Whether the list holds pay (R-2626); a list that is gone counts as one that does.</summary>
    public async Task<bool> HoldsPayAsync(string source, Guid? company, CancellationToken ct) =>
        readers.FirstOrDefault(r => string.Equals(r.Code, source, StringComparison.Ordinal)) is not { } reader || await PhoneGate.HoldsPayAsync(reader, company, ct).ConfigureAwait(false);

    /// <summary>The values of the filter <c>companyId</c>, however its letters are written (the lists read their filter without case); an empty one limits nothing and is not counted.</summary>
    public static IReadOnlyList<JsonElement> CompanyFilters(JsonElement query) => query.ValueKind != JsonValueKind.Object ? []
        : [.. query.EnumerateObject().Where(p => p.Name.Equals("companyId", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)).Select(p => p.Value)];
}
