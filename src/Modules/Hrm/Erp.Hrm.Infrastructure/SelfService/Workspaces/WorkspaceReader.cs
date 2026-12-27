using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService.Workspaces;

/// <summary>
/// What every workspace source shares (slice S1.26b, FR-HRM-SSP-03): the permission and data-scope checks of the caller, the company's date (never the real date: the injected clock
/// in the company's time zone) and the names of the people an item is about, shown only to a caller who may read persons (field-level security, GHR-02).
/// </summary>
internal sealed class WorkspaceReader(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, ICallerAccess caller, EmploymentApplier applier)
{
    private readonly Dictionary<Guid, DateOnly> _today = [];

    public HrmDbContext Db => db;

    public ICurrentActor Actor => actor;

    public DbContextScopeSource Source => new(db);

    public async Task<bool> HasAsync(string permission, CancellationToken ct) => await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);

    public async Task<IQueryable<T>> InScopeAsync<T>(ScopeTarget<T> target, CancellationToken ct) where T : class =>
        await scope.ApplyAsync(db.Set<T>().AsNoTracking(), target, "read", Source, ct).ConfigureAwait(false);

    /// <summary>The rows a right of another name covers (R-2670): the caller reads them, and holds the right for them.</summary>
    public async Task<IQueryable<T>> InScopeAsync<T>(ScopeTarget<T> target, string permission, CancellationToken ct) where T : class =>
        await scope.ApplyActionAsync(db.Set<T>().AsNoTracking(), target, permission, Source, ct).ConfigureAwait(false);

    /// <summary>The companies among these for which the caller holds the right.</summary>
    public async Task<List<Guid>> CoveredAsync(IEnumerable<Guid> companyIds, string permission, CancellationToken ct)
    {
        var held = new List<Guid>();
        foreach (var company in companyIds.Distinct())
        {
            if (await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false))
            {
                held.Add(company);
            }
        }

        return held;
    }

    /// <summary>The date in the company's time zone.</summary>
    public async Task<DateOnly> TodayAsync(Guid companyId, CancellationToken ct)
    {
        if (_today.TryGetValue(companyId, out var known))
        {
            return known;
        }

        var zone = await applier.ZoneAsync(companyId, ct).ConfigureAwait(false);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
        _today[companyId] = day;
        return day;
    }

    /// <summary>The company-date of an instant for each of the given companies (the day an item began waiting, shown as its age; slice S1.69b).</summary>
    public async Task<Func<Guid, DateTimeOffset, DateOnly>> LocalDateAsync(IEnumerable<Guid> companyIds, CancellationToken ct)
    {
        var zones = new Dictionary<Guid, TimeZoneInfo>();
        foreach (var company in companyIds.Distinct())
        {
            zones[company] = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        }

        return (company, at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zones[company]).DateTime);
    }

    /// <summary>The whole days between a company date and the company's today (never negative).</summary>
    public async Task<Func<Guid, DateOnly, int>> AgeInDaysAsync(IEnumerable<Guid> companyIds, CancellationToken ct)
    {
        var local = await LocalDateAsync(companyIds, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        return (company, since) => Math.Max(0, local(company, now).DayNumber - since.DayNumber);
    }

    /// <summary>The latest company date any company could have now (a UTC date plus one day), used to bound a query before each row is judged in its own company's date.</summary>
    public DateOnly OuterDate(int days) => DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(days + 1);

    public record Who(string EmployeeNo, string? Name);

    /// <summary>Employee number and, when the caller may read persons, the name of each employment.</summary>
    public async Task<Dictionary<Guid, Who>> WhoAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        if (employmentIds.Count == 0)
        {
            return [];
        }

        var ids = employmentIds.Distinct().ToList();
        var rows = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var people = rows.Select(r => r.PersonId).Distinct().ToList();
        var named = await (await TeamPeople.NamedAsync(db, scope, permissions, ct).ConfigureAwait(false)).Where(p => people.Contains(p.Id))
            .Select(p => new { p.Id, p.FirstName, p.LastName }).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new Who(r.EmployeeNo, named.GetValueOrDefault(r.PersonId) is { } p ? string.Join(' ', new[] { p.FirstName, p.LastName }.Where(s => !string.IsNullOrEmpty(s))) : null));
    }
}
