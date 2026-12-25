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
    public async Task<IQueryable<Employment>> ReadableAsync(IReadOnlyCollection<Guid> ids, IPermissionChecker permissions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        var query = db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id));
        return await permissions.HasPermissionAsync(EmploymentAccess.Scope.Resource + ".read", ct).ConfigureAwait(false)
            ? await scope.ApplyAsync(query, EmploymentAccess.Scope, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false)
            : query.Where(_ => false);
    }
}
