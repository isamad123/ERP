using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// An export built by hand whose reader shows a table as it is stored, made to follow the field rules like its page (R-3204, R-3199; FR-ADM-SEC-05): a column that shows a field the customer classed has that
/// class, so the export asks for the reason, the approval and the phone check the class asks for, and it is hidden from a person who may not read the field on every row. Until a customer classes one, the list
/// is untouched. A new reader that shows a stored figure is registered through <see cref="PlainExports.AddPlainExport"/> (test <c>PlainFigureTests</c>).
/// </summary>
internal sealed class PlainExportReader(IExportRowReader list, IReadOnlyList<PlainTable> tables, IFieldAccess fields, IPermissionChecker permissions, ResourceCatalog catalog) : IExportRowReader
{
    public string Code => list.Code;

    public string ReadPermission => list.ReadPermission;

    public bool LimitsToCompany => list.LimitsToCompany;

    public bool IsTable => list.IsTable;

    public IReadOnlyCollection<string> NeverReturned => list.NeverReturned;

    public bool HoldsPay => list.HoldsPay;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var columns = await list.ColumnsAsync(companyId, cancellationToken).ConfigureAwait(false);
        var classed = await ClassedAsync(cancellationToken).ConfigureAwait(false);
        return classed.Count == 0 ? columns : [.. columns.Select(c => classed.TryGetValue(c.Column.JsonName, out var found)
            ? (c.Column with { FieldClass = c.Column.FieldClass ?? found.Class }, found.Closed ? "hidden" : c.Access) : c)];
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        var page = await list.ReadPageAsync(query, after, limit, cancellationToken).ConfigureAwait(false);
        var classed = await ClassedAsync(cancellationToken).ConfigureAwait(false);
        if (classed.Count == 0)
        {
            return page;
        }

        var shown = new SortedSet<string>(page.SensitiveShown, StringComparer.Ordinal);
        foreach (var row in page.Rows)
        {
            foreach (var (name, found) in classed)
            {
                if (found.Closed)
                {
                    row.Remove(name);
                }
                else if (row[name] is JsonValue)
                {
                    shown.Add(name);
                }
            }
        }

        return page with { SensitiveShown = [.. shown] };
    }

    /// <summary>The names that show a classed field: its class, and whether the person may not read it.</summary>
    private async Task<Dictionary<string, (string Class, bool Closed)>> ClassedAsync(CancellationToken ct)
    {
        var names = new Dictionary<string, (string Class, bool Closed)>(StringComparer.Ordinal);
        if (FieldClassOverlay.Current is not { IsEmpty: false } overlay)
        {
            return names;
        }

        foreach (var table in tables)
        {
            var keys = overlay.KeysOf(table.Table).Where(table.Shows).ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            IReadOnlySet<string> closed = catalog.Find(table.Table) is not { } resource ? keys.ToHashSet(StringComparer.Ordinal)
                : table.ReadWith is var (scope, asked) ? await fields.ClosedAsync(resource.Fields, resource.IsScoped, permissions, scope, asked, ct).ConfigureAwait(false)
                : await fields.ClosedAsync(resource.Fields, resource.IsScoped, null, ct).ConfigureAwait(false);
            foreach (var key in keys)
            {
                foreach (var name in table.NamesOf(key))
                {
                    names[name] = (overlay.ClassOf(table.Table, key)!, closed.Contains(key) || (names.TryGetValue(name, out var before) && before.Closed));
                }
            }
        }

        return names;
    }
}

internal static class PlainExports
{
    /// <summary>Registers a hand-written list with the tables whose stored fields it shows and the names they have in its rows.</summary>
    public static IServiceCollection AddPlainExport(this IServiceCollection services, Func<IServiceProvider, IExportRowReader> list, params PlainTable[] tables) =>
        services.AddScoped<IExportRowReader>(sp => new PlainExportReader(list(sp), tables, sp.GetRequiredService<IFieldAccess>(), sp.GetRequiredService<IPermissionChecker>(), sp.GetRequiredService<ResourceCatalog>()));
}
