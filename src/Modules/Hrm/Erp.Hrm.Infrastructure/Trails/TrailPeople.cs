using System.Linq.Expressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>The data scopes of the trail permissions: the resource is <c>hrm.trails</c>, the action the permission's own (<c>read_person</c>, <c>read_team</c>, <c>assign</c>).</summary>
internal static class TrailScopes
{
    private const string Resource = "hrm.trails";

    public static readonly ScopeTarget<Employment> People = new(
        Resource,
        new Dictionary<ScopeDimension, Expression<Func<Employment, Guid?>>> { [ScopeDimension.Company] = e => e.CompanyId, [ScopeDimension.Employment] = e => e.Id },
        new Dictionary<string, Expression<Func<Employment, string?>>>());

    public static readonly ScopeTarget<TrailAssignment> Assignments = new(
        Resource,
        new Dictionary<ScopeDimension, Expression<Func<TrailAssignment, Guid?>>> { [ScopeDimension.Company] = a => a.CompanyId },
        new Dictionary<string, Expression<Func<TrailAssignment, string?>>>());

    /// <summary>A row of a company, to ask whether the caller's scope covers it.</summary>
    public static TrailAssignment Probe(Guid companyId) => new() { CompanyId = companyId, TargetKind = TrailTargets.Employees, Reason = "-" };
}

/// <summary>Employee numbers and names of people on a trail list: each name follows the caller's own field rules for that person and is written to the access log (R-533, R-601).</summary>
internal sealed class TrailPeople(HrmDbContext db, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog, IOrgStructure org)
{
    /// <summary>The most people one answer names; the total is always given.</summary>
    public const int Shown = 200;

    /// <summary>The first <see cref="Shown"/> of the given employments by number, each with its word of <paramref name="states"/> when given, and how many there are.</summary>
    public async Task<(IReadOnlyList<object> People, int Total)> ListAsync(IQueryable<Employment> employments, CancellationToken ct, IReadOnlyDictionary<Guid, string>? states = null)
    {
        var total = await employments.CountAsync(ct).ConfigureAwait(false);
        var rows = await employments.OrderBy(e => e.EmployeeNo).ThenBy(e => e.Id).Take(Shown).Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var cards = await new StrengthData(db, scope, fields, org, accessLog).CardsAsync([.. rows.Select(e => e.PersonId)], "view", ct).ConfigureAwait(false);
        return ([.. rows.Select(e => states is null
            ? (object)new { employmentId = e.Id, employeeNo = e.EmployeeNo, name = cards.GetValueOrDefault(e.PersonId)?.Name }
            : new { employmentId = e.Id, employeeNo = e.EmployeeNo, name = cards.GetValueOrDefault(e.PersonId)?.Name, state = states.GetValueOrDefault(e.Id) })], total);
    }

    /// <summary>The employments the caller may read among the given ones.</summary>
    public Task<IQueryable<Employment>> ReadableAsync(IReadOnlyCollection<Guid> ids, IPermissionChecker permissions, CancellationToken ct) => ReadableAsync(db, scope, ids, permissions, ct);

    public static async Task<IQueryable<Employment>> ReadableAsync(HrmDbContext db, IDataScopeFilter scope, IReadOnlyCollection<Guid> ids, IPermissionChecker permissions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        var wanted = ids.ToList();
        var query = db.Set<Employment>().AsNoTracking().Where(e => wanted.Contains(e.Id));
        return await permissions.HasPermissionAsync(EmploymentAccess.Scope.Resource + ".read", ct).ConfigureAwait(false)
            ? await scope.ApplyAsync(query, EmploymentAccess.Scope, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false)
            : query.Where(_ => false);
    }

    /// <summary>
    /// The employee numbers of the given people, in one reading (R-2332): only those the caller may read, and nothing else of them. A page that holds ids shows these and asks nothing more;
    /// somebody it does not find here is somebody the caller may not see.
    /// </summary>
    public static async Task<IReadOnlyList<TrailNumber>> NumbersAsync(HrmDbContext db, IDataScopeFilter scope, IReadOnlyCollection<Guid> ids, IPermissionChecker permissions, CancellationToken ct) =>
        ids.Count == 0 ? [] : await (await ReadableAsync(db, scope, ids, permissions, ct).ConfigureAwait(false)).OrderBy(e => e.EmployeeNo).ThenBy(e => e.Id)
            .Select(e => new TrailNumber(e.Id, e.EmployeeNo)).ToListAsync(ct).ConfigureAwait(false);
}

/// <summary>An employment and its employee number.</summary>
internal sealed record TrailNumber(Guid EmploymentId, string EmployeeNo);
