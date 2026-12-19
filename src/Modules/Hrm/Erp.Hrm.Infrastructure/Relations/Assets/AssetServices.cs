using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

/// <summary>Registration of asset custody, resources and consumables (slice S1.72d).</summary>
public static class AssetServices
{
    /// <summary>Both hosts: the asset service and the clearance source of unreturned assets.</summary>
    public static IServiceCollection AddHrmAssets(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IAssetService, AssetService>();
        services.AddScoped<ISeparationOpenItemSource, AssetCustodySource>();
        return services;
    }
}

/// <summary>
/// The assets a leaver still holds, as a blocking clearance item each (slice S1.72d item 23; FR-HRM-AST-02, FR-XM-29). It shows the tag and no amount; the recovery value is salary
/// class and HR reads it on the asset. Nothing is deducted: HR resolves the item on the settlement (returned, or recovered as a line HR approves, or written off with approval), and
/// the item disappears once the asset is returned (R-1561).
/// </summary>
internal sealed class AssetCustodySource(HrmDbContext db) : ISeparationOpenItemSource
{
    public string Code => AssetNames.ClearanceSource;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var rows = await (from i in db.Set<AssetIssue>().AsNoTracking()
                          join a in db.Set<Asset>().AsNoTracking() on i.AssetId equals a.Id
                          where i.EmploymentId == employmentId && i.Status == "issued"
                          orderby i.IssuedOn, i.Id
                          select new { i.Id, a.Tag, i.ExpectedReturnOn }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new SeparationOpenItem(Code, "issue:" + r.Id.ToString("D"), "hrm.separation.open.asset_custody", null, r.Tag, "/assets", true, r.ExpectedReturnOn))];
    }
}
