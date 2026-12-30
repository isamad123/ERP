using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>
/// The lists a person may export and their columns (slice S1.74d4, FR-ADM-INT-05, R-2208): the right to export and the list's own read permission, and only the columns this person may see for the company, without what never leaves by itself
/// (R-2573). The exchange asks all of it again (<see cref="FileExchange.OutgoingLists"/>).
/// </summary>
public sealed class ExportSources(IEnumerable<IExportRowReader> readers, ITenantConnectionProvider tenant, IPermissionChecker permissions, ICallerAccess access, ICustomFieldAdministration customFields,
    IEnumerable<PortableExportAreas> areas) : IExportSources
{
    public async Task<IReadOnlyList<ExportSourceView>> SourcesAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(ExportPermissions.Run, cancellationToken).ConfigureAwait(false);
        var sources = new List<ExportSourceView>();
        foreach (var reader in readers.OrderBy(r => r.Code, StringComparer.Ordinal))
        {
            if (OutgoingListRules.ListKeptIn(reader.Code, reader.IsTable) is null && await permissions.HasPermissionAsync(reader.ReadPermission, cancellationToken).ConfigureAwait(false))
            {
                sources.Add(new ExportSourceView(reader.Code, reader is IAlwaysHeldExport, reader.LimitsToCompany,
                    areas.Select(a => a.Tables.GetValueOrDefault(reader.Code)).FirstOrDefault(a => a is not null) ?? reader.Code.Split('.')[0]));
            }
        }

        return sources;
    }

    public async Task<IReadOnlyList<ExportSourceColumn>> ColumnsAsync(string code, Guid? companyId, CancellationToken cancellationToken)
    {
        await RequireAsync(ExportPermissions.Run, cancellationToken).ConfigureAwait(false);
        var reader = readers.FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.Ordinal)) ?? throw new ExportException("errors.export.source_unknown", 404);
        await RequireAsync(reader.ReadPermission, cancellationToken).ConfigureAwait(false);
        if (OutgoingListRules.ListKeptIn(reader.Code, reader.IsTable) is not null)
        {
            throw new ExportException(FileExchangeException.KeptIn, 400);
        }

        var company = await ExportService.CompanyAsync(tenant, access, companyId, cancellationToken).ConfigureAwait(false);
        var columns = new List<ExportSourceColumn>();
        foreach (var (column, level) in await reader.ColumnsAsync(company, cancellationToken).ConfigureAwait(false))
        {
            if (level == "hidden" || reader.NeverReturned.Contains(column.JsonName) || OutgoingListRules.ColumnKeptIn(reader.Code, column.Key))
            {
                continue;
            }

            if (!column.IsCustom)
            {
                columns.Add(new ExportSourceColumn(column.JsonName, column.Key, column.FieldClass, level, null, reader.PersonNames.Contains(column.JsonName)));
                continue;
            }

            // The one column that holds the customer's own fields: each stands for itself, with its own access (FR-KRN-MET-02).
            foreach (var field in (await customFields.FormAsync(reader.Code, company, cancellationToken).ConfigureAwait(false))?.Items.Where(f => !f.Retired) ?? [])
            {
                var name = FieldAccessMap.CustomPrefix + field.FieldKey;
                columns.Add(new ExportSourceColumn(name, name, column.FieldClass, field.Access == "masked" ? "masked" : level, field.Label));
            }
        }

        return columns;
    }

    private async Task RequireAsync(string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            throw new ExportException("errors.access.forbidden", 403);
        }
    }
}
