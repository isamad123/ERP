using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>An employee found by name or number: enough to choose the right one, nothing else of the record.</summary>
internal sealed record FoundPerson(Guid EmploymentId, Guid? UserId, string EmployeeNo, string Name, bool Current);

/// <summary>
/// Finds the employees a function must name when its user reads no employee records (G1; R-3266, R-3268): a case names its parties and team, a requisition its hiring manager, an interview its
/// panel. The calling service asks its own right for the companies first and writes the access log; at least two characters, at most fifteen people, name and employee number only.
/// </summary>
internal static class PeopleFinder
{
    private const int Most = 15;
    private const int ShortestSearch = 2;
    private const int LongestSearch = 100;
    private static readonly string[] Current = ["active", "on_notice"];

    public static async Task<IReadOnlyList<FoundPerson>> FindAsync(HrmDbContext db, IReadOnlyCollection<Guid> companies, string? search, bool currentOnly, bool withSignInOnly, CancellationToken ct)
    {
        var words = ListSearch.Fold(search?.Trim() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (search is null || search.Trim().Length is < ShortestSearch or > LongestSearch || words.Length == 0)
        {
            return [];
        }

        var query = from e in db.Set<Employment>().AsNoTracking()
                    join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                    where companies.Contains(e.CompanyId) && p.AnonymisedAt == null && (!currentOnly || Current.Contains(e.Status)) && (!withSignInOnly || e.UserRef != null)
                    select new { e.Id, e.UserRef, e.EmployeeNo, e.Status, p.FirstName, p.MiddleName, p.LastName, p.NameLocal };
        foreach (var word in words)
        {
            var like = ListSearch.Pattern(word);
            query = query.Where(x => EF.Functions.ILike(HrmDbContext.SearchFold(x.EmployeeNo), like, ListSearch.Escape) || EF.Functions.ILike(HrmDbContext.SearchFold(x.FirstName), like, ListSearch.Escape)
                || EF.Functions.ILike(HrmDbContext.SearchFold(x.MiddleName!), like, ListSearch.Escape) || EF.Functions.ILike(HrmDbContext.SearchFold(x.LastName!), like, ListSearch.Escape)
                || EF.Functions.ILike(HrmDbContext.SearchFold(x.NameLocal!), like, ListSearch.Escape));
        }

        var rows = await query.OrderBy(x => x.FirstName).ThenBy(x => x.LastName).ThenBy(x => x.EmployeeNo).Take(Most).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(x => new FoundPerson(x.Id, x.UserRef, x.EmployeeNo, string.IsNullOrWhiteSpace(x.LastName) ? x.FirstName : x.FirstName + " " + x.LastName, Current.Contains(x.Status)))];
    }
}
