using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>What a file that is made by itself, for a report schedule or a file exchange, leaves out (X3, R-3902).</summary>
internal static class UnattendedFiles
{
    /// <summary>
    /// The request without the columns that name people (<see cref="IExportRowReader.PersonNames"/>): such a file needs a reason, and nobody gives one here. Everything else is judged as before, and a request that held names
    /// alone has no columns left, which the export centre refuses.
    /// </summary>
    public static ExportRequest WithoutNames(IEnumerable<IExportRowReader> readers, ExportRequest request) =>
        request.Columns is null || Names(readers, request.Source) is not { Count: > 0 } names ? request : request with { Columns = [.. request.Columns.Where(c => c.Field?.Trim() is not { } field || !names.Contains(field))] };

    /// <summary>The same for columns by name.</summary>
    public static IReadOnlyList<string>? WithoutNames(IEnumerable<IExportRowReader> readers, string? source, IReadOnlyList<string>? columns) =>
        columns is null || Names(readers, source) is not { Count: > 0 } names ? columns : [.. columns.Where(c => c is null || !names.Contains(c.Trim()))];

    private static IReadOnlyCollection<string>? Names(IEnumerable<IExportRowReader> readers, string? source) =>
        readers.FirstOrDefault(r => string.Equals(r.Code, source?.Trim(), StringComparison.Ordinal))?.PersonNames;
}
