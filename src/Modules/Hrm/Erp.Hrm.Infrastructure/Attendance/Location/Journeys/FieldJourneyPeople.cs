using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>Employee numbers and names of people on a journey list: each name follows the caller's own field rules for that person and is written to the access log (R-533, R-601).</summary>
internal sealed class FieldJourneyPeople(HrmDbContext db, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog, IOrgStructure org)
{
    /// <summary>The most people one answer names; the total is always given.</summary>
    public const int Shown = 200;

    /// <summary>The first <see cref="Shown"/> of the given employments by number, and how many there are.</summary>
    public async Task<(IReadOnlyList<object> People, int Total)> ListAsync(IQueryable<Employment> employments, CancellationToken ct)
    {
        var total = await employments.CountAsync(ct).ConfigureAwait(false);
        var rows = await employments.OrderBy(e => e.EmployeeNo).ThenBy(e => e.Id).Take(Shown).Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var data = new StrengthData(db, scope, fields, org, accessLog);
        var cards = await data.CardsAsync([.. rows.Select(e => e.PersonId)], "view", ct).ConfigureAwait(false);
        return ([.. rows.Select(e => (object)new { employmentId = e.Id, employeeNo = e.EmployeeNo, name = cards.GetValueOrDefault(e.PersonId)?.Name })], total);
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
