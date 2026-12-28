using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// Finding the people a case names (G1 line A14, R-3268; FR-HRM-ERL-01): whoever runs cases must name the parties and the team, and reads no employee records for it. The answer holds what
/// the case itself shows of its parties and members (name and employee number) and nothing more.
/// </summary>
internal sealed partial class CaseService
{
    private const int PeopleFound = 15;
    private const int ShortestSearch = 2;
    private const int LongestSearch = 100;

    public async Task<PeopleResult> PeopleAsync(Guid? companyId, string? search, bool team, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MaySetUpAsync(company, cancellationToken).ConfigureAwait(false) && !await OwnsRunningCaseAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var words = ListSearch.Fold(search?.Trim() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (search is null || search.Trim().Length is < ShortestSearch or > LongestSearch || words.Length == 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { items = Array.Empty<object>() });
        }

        // The parties are employees of the case's company; a team may take in somebody of another company of the group, where the caller holds the same right.
        List<Guid> companies = [company];
        if (team)
        {
            foreach (var other in await db.Database.SqlQuery<Guid>($"select id as \"Value\" from org.companies where not is_deleted and id <> {company}").ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await MaySetUpAsync(other, cancellationToken).ConfigureAwait(false))
                {
                    companies.Add(other);
                }
            }
        }

        // Somebody who left can still be a party (a complaint of last month); a team is made of people with a current employment and a sign-in (R-1193).
        var query = from e in db.Set<Employment>().AsNoTracking()
                    join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                    where companies.Contains(e.CompanyId) && p.AnonymisedAt == null && (!team || (e.UserRef != null && Current.Contains(e.Status)))
                    select new { e.Id, e.UserRef, e.EmployeeNo, e.Status, p.FirstName, p.MiddleName, p.LastName, p.NameLocal };
        foreach (var word in words)
        {
            var like = ListSearch.Pattern(word);
            query = query.Where(x => EF.Functions.ILike(HrmDbContext.SearchFold(x.EmployeeNo), like, ListSearch.Escape) || EF.Functions.ILike(HrmDbContext.SearchFold(x.FirstName), like, ListSearch.Escape)
                || EF.Functions.ILike(HrmDbContext.SearchFold(x.MiddleName!), like, ListSearch.Escape) || EF.Functions.ILike(HrmDbContext.SearchFold(x.LastName!), like, ListSearch.Escape)
                || EF.Functions.ILike(HrmDbContext.SearchFold(x.NameLocal!), like, ListSearch.Escape));
        }

        var rows = await query.OrderBy(x => x.FirstName).ThenBy(x => x.LastName).ThenBy(x => x.EmployeeNo).Take(PeopleFound).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (team)
        {
            rows = [.. rows.DistinctBy(x => x.UserRef)]; // one line for somebody employed by two companies
        }

        if (rows.Count > 0)
        {
            // Logged as a read about cases: only the cases' auditors list it, so the log does not tell others who runs one (review S1.72 M8).
            await accessLog.RecordAsync(CaseNames.Resource, null, ["parties"], "view", rows.Count, "case_people", "company:" + company.ToString("D"), cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(x => new { employmentId = x.Id, userId = team ? x.UserRef : null, employeeNo = x.EmployeeNo, name = Display(x.FirstName, x.LastName), current = Current.Contains(x.Status) }).ToList(),
        });
    }

    private async Task<bool> MaySetUpAsync(Guid company, CancellationToken ct) =>
        (await permissions.HasPermissionAsync(CasePermissions.Create, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(new Case { CompanyId = company }, CaseAccess.Scope, "create", Source, ct).ConfigureAwait(false))
        || (await permissions.HasPermissionAsync(CasePermissions.TypesManage, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(new CaseType { CompanyId = company }, CaseTypeAccess.Scope, "manage", Source, ct).ConfigureAwait(false));

    /// <summary>The owner of a case that still runs adds its team, whatever role they hold; a party never counts.</summary>
    private async Task<bool> OwnsRunningCaseAsync(Guid company, CancellationToken ct)
    {
        var running = CaseParties.NotPartyTo(db, db.Set<Case>().AsNoTracking().Where(c => c.CompanyId == company && c.Status != CaseStatuses.Closed && c.Status != CaseStatuses.Withdrawn), actor.UserId);
        var owned = CaseParties.Live(db, db.Set<CaseMember>().AsNoTracking().Where(m => m.UserId == actor.UserId && m.Role == CaseRoles.Owner));
        return await running.AnyAsync(c => owned.Any(m => m.CaseId == c.Id), ct).ConfigureAwait(false);
    }
}
