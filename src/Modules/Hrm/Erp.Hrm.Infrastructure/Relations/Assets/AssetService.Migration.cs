using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

internal sealed partial class AssetService
{
    /// <summary>The import template of a later Assets module (FR-HRM-AST-05): the columns, the codes they take, and the stable ids that link the rows (R-1564).</summary>
    public async Task<PeopleResult> MigrationTemplateAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return Done(new
        {
            version = 1,
            note = "Rows link by the stable ids below; a later Assets module must keep them. Money is exact text with four decimals. The serial is plain text here and is sealed on import.",
            stableIds = new[]
            {
                new { table = "hrm.asset_types", key = "company_id + code" },
                new { table = "hrm.assets", key = "company_id + tag" },
                new { table = "hrm.asset_issues", key = "id (uuid), employment by employee_no" },
                new { table = "hrm.resources", key = "company_id + code" },
            },
            columns = new[]
            {
                new { name = "assetTypeId", type = "uuid", required = true },
                new { name = "tag", type = "text(60)", required = true },
                new { name = "description", type = "text(500)", required = false },
                new { name = "serial", type = "text(120)", required = false },
                new { name = "condition", type = "new|good|fair|poor", required = false },
                new { name = "recoveryValue", type = "decimal(19,4)", required = false },
                new { name = "acquiredOn", type = "date", required = false },
            },
        });
    }

    /// <summary>
    /// The link repair report (FR-HRM-AST-05): an asset marked issued with no open issue, an open issue whose asset is not marked issued, and an open issue for someone who has left.
    /// Nothing is changed; HR repairs each by returning, re-issuing or marking lost.
    /// </summary>
    public async Task<PeopleResult> LinkReportAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(companyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return Done(new { issuedWithoutIssue = Array.Empty<object>(), issueWithoutIssuedAsset = Array.Empty<object>(), outWithPeopleWhoLeft = Array.Empty<object>() });
        }

        var open = db.Set<AssetIssue>().AsNoTracking().Where(i => i.CompanyId == company && i.Status == "issued");
        var a = await db.Set<Asset>().AsNoTracking().Where(x => x.CompanyId == company && x.Status == "issued" && !open.Any(i => i.AssetId == x.Id)).Select(x => new { x.Id, x.Tag }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var b = await (from i in open join x in db.Set<Asset>().AsNoTracking() on i.AssetId equals x.Id where x.Status != "issued" select new { IssueId = i.Id, x.Tag, x.Status }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var c = await (from i in open join e in db.Set<Employment>().AsNoTracking() on i.EmploymentId equals e.Id join x in db.Set<Asset>().AsNoTracking() on i.AssetId equals x.Id
                       where e.Status != "active" && e.Status != "on_notice" select new { IssueId = i.Id, x.Tag, e.EmployeeNo }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { issuedWithoutIssue = a, issueWithoutIssuedAsset = b, outWithPeopleWhoLeft = c });
    }
}
