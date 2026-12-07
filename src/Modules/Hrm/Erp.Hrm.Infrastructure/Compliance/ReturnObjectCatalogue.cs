using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Packs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// The read-only list of loaded return and tax-certificate template objects (R-582, ruling R-581 "Yes, G2"; FR-HRM-CPL-02, FR-HRM-CPL-04, GHR-08): the rows of <c>hrm.statutory_return_templates</c> of kind
/// return and certificate (inactive ones too) in the caller's data scope, each with the pack object it came from (pack id, pack version, the object's version and validation record, read through the kernel's
/// <see cref="IPackManager"/>, only for a caller who may read packs) and the state of its document layout (active template of that code in English and Urdu). Writes nothing and offers no editor: a layout still
/// arrives only as pack data (R-550, R-560). No statutory value is read or shown beyond the layout's own code.
/// </summary>
internal sealed class ReturnObjectCatalogue(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IPackManager packs,
    ITemplateDocuments documents) : IReturnObjectCatalogue
{
    private const int Most = 500;
    private static readonly string[] Languages = ["en", "ur"];

    public async Task<PeopleResult> ListAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<StatutoryReturnTemplate>().AsNoTracking(), StatutoryReturnTemplateAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var rows = await q.Where(t => t.Kind == ComplianceKinds.Return || t.Kind == ComplianceKinds.Certificate)
            .OrderBy(t => t.CompanyId).ThenBy(t => t.Kind).ThenBy(t => t.Code).Take(Most).ToListAsync(cancellationToken).ConfigureAwait(false);

        var canReadPacks = await permissions.HasPermissionAsync(PackPermissions.Read, cancellationToken).ConfigureAwait(false);
        var origins = new Dictionary<(string Code, Guid? Company), PackItemView>();
        var packOf = new Dictionary<(string Code, Guid? Company), (string Id, string Version)>();
        if (canReadPacks)
        {
            foreach (var pack in (await packs.OverviewAsync(cancellationToken).ConfigureAwait(false)).Installed)
            {
                var items = await packs.ItemsAsync(pack.PackId, false, cancellationToken).ConfigureAwait(false);
                foreach (var item in items?.Items.Where(i => i.Type == ComplianceEvents.PackObjectType) ?? [])
                {
                    origins[(item.Key, item.CompanyId)] = item;
                    packOf[(item.Key, item.CompanyId)] = (pack.PackId, pack.Version);
                }
            }
        }

        var layouts = new Dictionary<(string Code, Guid Company), object>();
        var items2 = new List<object>(rows.Count);
        foreach (var t in rows)
        {
            var layoutCode = (t.Layout.RootElement.TryGetProperty("documentTemplate", out var c) ? c.GetString() : null);
            object? layout = null;
            if (layoutCode is not null)
            {
                if (!layouts.TryGetValue((layoutCode, t.CompanyId), out layout))
                {
                    var found = new List<string>();
                    foreach (var language in Languages)
                    {
                        if (await documents.FindActiveAsync(layoutCode, language, ReturnEvents.OwnerType, t.CompanyId, cancellationToken).ConfigureAwait(false) is not null)
                        {
                            found.Add(language);
                        }
                    }

                    layout = new { code = layoutCode, activeLanguages = found };
                    layouts[(layoutCode, t.CompanyId)] = layout;
                }
            }

            origins.TryGetValue((t.Code, t.CompanyId), out var origin);
            var from = packOf.GetValueOrDefault((t.Code, t.CompanyId));
            items2.Add(new
            {
                t.Id,
                t.CompanyId,
                t.Code,
                name = ComplianceService.Names(t.NameI18n),
                t.Kind,
                t.Authority,
                t.FileType,
                t.Source,
                t.VersionNo,
                t.IsActive,
                status = t.IsActive ? "active" : "retired",
                documentLayout = layout,
                pack = origin is null ? null : new
                {
                    packId = from.Id,
                    packVersion = from.Version,
                    objectVersion = origin.Version,
                    changedByCustomer = origin.Changed,
                    retiredIn = origin.RetiredIn,
                    validation = origin.Validation is JsonObject v ? v.DeepClone() : null,
                },
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = items2, packsReadable = canReadPacks });
    }
}
