using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService.Workspaces;

/// <summary>
/// The HR and payroll workspaces and client availability (slice S1.26b; FR-HRM-SSP-03, -10, GHR-10). A workspace is the merge of the sources registered for it, each under its own permission and
/// data scope; the answer is one page of items by due date with the total of every source, so a long queue never travels whole (low-bandwidth rule). The same answer serves any client.
/// </summary>
internal sealed class WorkspaceService(IEnumerable<IWorkspaceSource> sources, IPermissionChecker permissions, ISettings settings, HrmDbContext db, ICurrentActor actor) : IWorkspaceService
{
    private const int MaxPageSize = 50;
    private const int MaxTake = 200;

    public async Task<PeopleResult> ReadAsync(string workspace, string? source, int page, int pageSize, CancellationToken cancellationToken)
    {
        var permission = workspace switch
        {
            TeamNames.WorkspaceHr => SelfServicePermissions.WorkspaceHr,
            TeamNames.WorkspacePayroll => SelfServicePermissions.WorkspacePayroll,
            _ => null,
        };
        if (permission is null)
        {
            return PeopleResult.NotFound;
        }

        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var take = Math.Min(page * pageSize, MaxTake);
        var chosen = sources.Where(s => s.Workspace == workspace && (string.IsNullOrEmpty(source) || s.Code == source)).OrderBy(s => s.Code, StringComparer.Ordinal).ToList();
        var results = new List<WorkspaceSourceResult>();
        foreach (var s in chosen)
        {
            results.Add(await s.ReadAsync(new WorkspaceQuery(workspace, take), cancellationToken).ConfigureAwait(false));
        }

        var items = results.SelectMany(r => r.Items).OrderBy(i => i.Due is null).ThenBy(i => i.Due).ThenBy(i => i.Source, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal)
            .Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            workspace,
            page,
            pageSize,
            total = results.Sum(r => r.Total),
            sources = results.Select(r => new { code = r.Source, total = r.Total }),
            items = items.Select(i => new
            {
                source = i.Source,
                kind = i.Kind,
                id = i.Id,
                employeeNo = i.EmployeeNo,
                subject = i.Subject,
                owner = i.OwnerKind,
                ownerUserId = i.OwnerUserId,
                mine = i.OwnerUserId is { } o && o == actor.UserId,
                due = i.Due,
                status = i.Status,
                link = i.Link,
                action = i.Action,
                since = i.Since,
                ageDays = i.AgeDays,
                detail = i.Detail,
            }),
        });
    }

    public async Task<PeopleResult> FunctionsAsync(CancellationToken cancellationToken)
    {
        var company = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).OrderByDescending(e => e.IsPrimary).Select(e => (Guid?)e.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var code in TeamNames.Functions)
        {
            var value = (await settings.GetAsync(TeamNames.WebSetting(code), company, cancellationToken).ConfigureAwait(false)).Value;
            items.Add(new { code, web = value.ValueKind != JsonValueKind.False });
        }

        // S1.69d (R-1575): the role workspaces the phone app may show; a workspace a company switched off for phones is false here (the person's role and the licence are checked by the app and the server).
        var workspaces = new List<object>();
        foreach (var code in TeamNames.MobileWorkspaces)
        {
            var value = (await settings.GetAsync(TeamNames.MobileSetting(code), company, cancellationToken).ConfigureAwait(false)).Value;
            workspaces.Add(new { code, mobile = value.ValueKind != JsonValueKind.False });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items, workspaces });
    }
}
